using System.Collections.Concurrent;
using JobScraper.Automation;
using JobScraper.Jobs;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Options;

namespace JobScraper;

/// <summary>
/// Background loop: every tick, reloads the site templates from disk (so adding/editing a site needs no restart),
/// runs any site whose interval has elapsed, and appends newly-seen jobs to the CSV.
/// </summary>
public sealed class ScraperWorker(
    TemplateLoader loader,
    SiteScraper scraper,
    CsvJobStore store,
    ScraperStatus status,
    JobEvents events,
    IOptions<ScraperOptions> options,
    IHostEnvironment env,
    ILogger<ScraperWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, DateTime> _nextRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        logger.LogInformation("Job scraper started. Sites: {Sites}  Output: {Csv}", ResolvePath(o.SitesDirectory), store.FilePath);

        using var gate = new SemaphoreSlim(Math.Max(1, o.MaxConcurrency));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, o.TickSeconds)));

        do
        {
            IReadOnlyList<SiteTemplate> sites;
            try
            {
                sites = loader.LoadAll(ResolvePath(o.SitesDirectory), ResolvePath(o.PresetsDirectory));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to load site templates");
                continue;
            }

            var now = DateTime.UtcNow;
            status.SitesLoaded = sites.Count(s => s.Enabled);
            status.IntervalMinutes = o.DefaultIntervalMinutes;
            status.Schedules = sites.Where(s => s.Enabled)
                .GroupBy(s => Math.Max(1, s.IntervalMinutes ?? o.DefaultIntervalMinutes)).ToDictionary(g => g.Key, g => g.Count());
            foreach (var site in sites.Where(s => s.Enabled))
            {
                if (_nextRun.TryGetValue(site.Name, out var due) && due > now) continue;
                if (!_running.TryAdd(site.Name, 0)) continue;

                var interval = TimeSpan.FromMinutes(Math.Max(1, site.IntervalMinutes ?? o.DefaultIntervalMinutes));
                _nextRun[site.Name] = now + interval;

                _ = Task.Run(async () =>
                {
                    await gate.WaitAsync(stoppingToken);
                    try { await RunSiteAsync(site, stoppingToken); }
                    finally { gate.Release(); _running.TryRemove(site.Name, out _); }
                }, stoppingToken);
            }
            status.NextDueUtc = _nextRun.IsEmpty ? null : _nextRun.Values.Min();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunSiteAsync(SiteTemplate site, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        status.Polling();
        try
        {
            var scrape = await scraper.ScrapeFullAsync(site, ct);
            var jobs = scrape.Jobs;

            // Detail lookups (e.g. exact posting dates) are only made for jobs about to be recorded, and recorded in
            // batches so a long first run (every job is new) saves its progress as it goes.
            var added = 0;
            foreach (var batch in jobs.Where(j => !store.IsKnown(j)).Chunk(100))
            {
                var ready = await scraper.EnrichAsync(site, batch, ct);
                foreach (var j in store.AddNew(ready))
                {
                    added++;
                    logger.LogDebug("  + {Title} | {Location} | {Url}", j.Title, j.Location, j.Url);
                }
            }
            logger.LogInformation("{Site}: {Found} jobs found, {New} new ({Ms} ms)",
                site.Name, jobs.Count, added, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            if (jobs.Count == 0)
                logger.LogWarning("{Site}: template matched zero jobs - the site may have changed ({File})", site.Name, site.SourceFile);
            status.Polled(site.Name, added);
            if (added > 0) events.OnJobsAdded();

            // Jobs no longer on the site stay in the CSV, marked with when that was noticed.
            try
            {
                var change = store.UpdatePresence(site.Name, scrape.Listed, scrape.Complete);
                if (change.Removed > 0 || change.Back > 0)
                    logger.LogInformation("{Site}: {Removed} jobs no longer posted, {Back} posted again", site.Name, change.Removed, change.Back);
                else if (change.Skipped is { } why && jobs.Count > 0)
                    logger.LogDebug("{Site}: not checking for removed jobs: {Why}", site.Name, why);
            }
            catch (IOException ex)
            {
                logger.LogWarning("{Site}: couldn't record removed jobs ({Error}); trying again next poll", site.Name, ex.Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status.Stopped();
        }
        catch (Exception ex)
        {
            logger.LogError("{Site}: scrape failed: {Error}", site.Name, ex.Message);
            status.Failed(site.Name, ex.Message);
        }
    }

    private string ResolvePath(string p) => Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p);
}
