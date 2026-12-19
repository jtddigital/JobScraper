using System.Collections.Concurrent;
using JobScraper.Automation;
using JobScraper.Jobs;
using JobScraper.Scraping;
using JobScraper.Companies;
using JobScraper.Templates;
using Microsoft.Extensions.Options;

namespace JobScraper;

/// <summary>
/// Background loop: every tick, reloads the site templates from disk (so adding/editing a site needs no restart),
/// runs any site whose interval has elapsed, and records newly-seen jobs in the database. Each site's next run is saved,
/// so after a restart sites keep their schedule instead of all being polled at once.
/// </summary>
public sealed class ScraperWorker(
    SiteCatalog catalog,
    SiteHealth health,
    SiteScraper scraper,
    JobStore store,
    ScraperStatus status,
    JobEvents events,
    JobScraper.Data.JobDb db,
    DuplicateJobs duplicates,
    IOptions<ScraperOptions> options,
    IHostEnvironment env,
    ILogger<ScraperWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, DateTime> _nextRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The aggregator sites (job searches across job boards, such as Adzuna), whose copies company sites replace.</summary>
    private volatile string[] _aggregators = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        logger.LogInformation("Job scraper started. Sites: {Sites}  Database: {Db}", ResolvePath(o.SitesDirectory), store.DatabasePath);
        foreach (var (site, due) in store.LoadSchedule()) _nextRun[site] = due;
        PlatformPauses.Restore(db);
        HostGroups.Changed += () => PlatformPauses.Save(db);

        using var gate = new SemaphoreSlim(Math.Max(1, o.MaxConcurrency));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, o.TickSeconds)));

        do
        {
            IReadOnlyList<SiteTemplate> sites;
            try
            {
                sites = catalog.Load().Templates; // the site files, and the companies added or changed on the Companies screen
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to load site templates");
                continue;
            }

            var now = DateTime.UtcNow;
            foreach (var name in catalog.TakeRunRequests()) _nextRun[name] = now; // Run now, from the Companies screen
            var enabled = sites.Where(s => s.Enabled).ToList();
            _aggregators = [.. sites.Where(s => s.Aggregator).Select(s => s.Name)];
            status.SitesLoaded = enabled.Count;
            status.IntervalMinutes = o.IntervalFor(null);
            status.Schedules = enabled.GroupBy(s => o.IntervalFor(s.IntervalMinutes)).ToDictionary(g => g.Key, g => g.Count());

            // Sites with no saved schedule (the first start, or new sites) are spread over their first interval.
            var unscheduled = enabled.Where(s => !_nextRun.ContainsKey(s.Name)).ToList();
            for (var i = 0; i < unscheduled.Count; i++)
            {
                var site = unscheduled[i];
                var interval = TimeSpan.FromMinutes(o.IntervalFor(site.IntervalMinutes));
                var due = now + interval * i / Math.Max(1, unscheduled.Count);
                _nextRun[site.Name] = due;
                if (due > now) store.SaveSchedule(site.Name, due, null);
            }

            foreach (var site in enabled)
            {
                if (_nextRun.TryGetValue(site.Name, out var due) && due > now) continue;

                // Its platform refused JobScraper (a bot check, or too many requests): check it after the pause instead.
                if (HostGroups.PausedForKey(HostGroups.KeyOf(site.Request.Url)) is { } pause)
                {
                    var after = pause.UntilUtc + TimeSpan.FromSeconds(Random.Shared.Next(0, 300));
                    _nextRun[site.Name] = after;
                    store.SaveSchedule(site.Name, after, null);
                    continue;
                }
                if (!_running.TryAdd(site.Name, 0)) continue;

                var interval = TimeSpan.FromMinutes(o.IntervalFor(site.IntervalMinutes));
                var next = now + interval;
                _nextRun[site.Name] = next;
                store.SaveSchedule(site.Name, next, now);

                _ = Task.Run(async () =>
                {
                    // One site per job platform at a time (all Workday tenants share Workday's limits), then a free slot.
                    IDisposable lane;
                    try
                    {
                        lane = await HostGroups.EnterAsync(HostGroups.KeyOf(site.Request.Url), stoppingToken);
                        try { await gate.WaitAsync(stoppingToken); }
                        catch (OperationCanceledException) { lane.Dispose(); throw; }
                    }
                    catch (OperationCanceledException)
                    {
                        _running.TryRemove(site.Name, out _);
                        return;
                    }
                    try { await RunSiteAsync(site, stoppingToken); }
                    finally { gate.Release(); lane.Dispose(); _running.TryRemove(site.Name, out _); }
                }, stoppingToken);
            }
            status.NextDueUtc = enabled.Select(s => _nextRun.TryGetValue(s.Name, out var d) ? d : (DateTime?)null).Where(d => d > now).Min();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunSiteAsync(SiteTemplate site, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        status.Polling();
        var log = RunLog.Begin();
        log.Add($"Checking {site.Name} ({site.Request.Method.ToUpperInvariant()} {site.Request.Url})");
        try
        {
            // Big listings on platforms that limit requests: routine checks read only the first pages (the newest jobs), and
            // the whole listing is read once every FullEveryHours.
            var quick = false;
            if (site.Pagination is { QuickPages: > 0 } paging && health.LastFull(site.Name) is { } lastFull &&
                DateTime.UtcNow - lastFull < TimeSpan.FromHours(Math.Max(1, paging.FullEveryHours)))
            {
                quick = true;
                paging.MaxPages = Math.Min(paging.MaxPages, paging.QuickPages.Value);
                log.Add($"Quick check: the first {paging.MaxPages} pages (the newest jobs). The whole list was read " +
                        $"{(DateTime.UtcNow - lastFull).TotalHours:0.#} h ago; it's read every {paging.FullEveryHours} h");
            }

            // The jobs already in the list: a quick check of a newest-first listing stops at a page with none new.
            var known = store.Known(site.Name);

            // A one-request listing read in full within the last day: ask the site whether it changed since (ETag).
            SiteScraper.ListingVersion? version = null;
            if (SiteScraper.IsSingleRequest(site))
            {
                var fresh24h = health.LastFull(site.Name) is { } lf && DateTime.UtcNow - lf < TimeSpan.FromHours(24);
                version = new SiteScraper.ListingVersion { IfNoneMatch = fresh24h ? health.ETag(site.Name, site.Request.Url) : null };
            }
            var scrape = await scraper.ScrapeFullAsync(site, ct, quick ? known.Contains : null, version);
            if (scrape.Unchanged)
            {
                var ms = (int)(DateTime.UtcNow - started).TotalMilliseconds;
                var (found0, listed0) = health.Unchanged(site.Name, ms);
                log.Add($"Done: not changed since the last check ({found0} jobs)");
                health.Record(site.Name, started, DateTime.UtcNow, true, found0, listed0, 0, true, null, log.ToString());
                logger.LogInformation("{Site}: not changed since the last check ({Ms} ms)", site.Name, ms);
                status.Polled(site.Name, 0);
                return;
            }
            var listingComplete = quick || scrape.Complete; // a quick check stops early by design
            var jobs = scrape.Jobs;

            // Detail lookups (e.g. exact posting dates) are only made for jobs about to be recorded, and recorded in
            // batches so a long first run (every job is new) saves its progress as it goes; at most MaxPerRun a check.
            var fresh = jobs.Count(j => !known.Contains(j));
            log.Add(fresh == 0 ? "No new jobs: every one is already in the list" : $"{fresh} not in the list yet; recording them");
            var added = 0;
            var budget = new SiteScraper.DetailBudget(site.Detail?.MaxPerRun ?? int.MaxValue);
            var candidates = jobs.Where(j => !known.Contains(j)).ToList();

            // One listing per job: an aggregator's copies of jobs already in the list (from a company's own site) aren't added.
            if (site.Aggregator && candidates.Count > 0)
            {
                var (keep, skipped) = duplicates.WithoutListedElsewhere(site.Name, candidates);
                if (skipped > 0) log.Add($"{skipped} of them are already in the list from another site: not added again");
                candidates = keep;
            }
            var replaced = 0;
            foreach (var batch in candidates.Chunk(100))
            {
                var ready = await scraper.EnrichAsync(site, batch, ct, budget);
                var batchAdded = store.AddNew(site.Name, ready);
                foreach (var j in batchAdded)
                {
                    added++;
                    logger.LogDebug("  + {Title} | {Location} | {Url}", j.Title, j.Location, j.Url);
                }
                // A company's own copy replaces an aggregator's copy found earlier (keeping marks and what was notified).
                if (!site.Aggregator) replaced += duplicates.ReplaceAggregatorCopies(site.Name, batchAdded, _aggregators);
            }
            if (replaced > 0) log.Add($"{replaced} of the new jobs were already in the list from a job search (Adzuna): this site's copy replaces it");
            if (budget.Skipped > 0)
                log.Add($"Detail lookups: {site.Detail!.MaxPerRun} made (the most per check); {budget.Skipped} jobs recorded with what the listing says");
            logger.LogInformation("{Site}: {Found} jobs found, {New} new ({Ms} ms)",
                site.Name, jobs.Count, added, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            health.Succeeded(site.Name, jobs.Count, scrape.Listed.Count, added, listingComplete, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            if (!quick) health.MarkFull(site.Name);
            if (version is not null) health.SaveETag(site.Name, site.Request.Url, version.ETag);
            log.Add($"Done: {jobs.Count} jobs, {added} new");
            health.Record(site.Name, started, DateTime.UtcNow, true, jobs.Count, scrape.Listed.Count, added, listingComplete, null, log.ToString());
            if (jobs.Count == 0)
                logger.LogWarning("{Site}: template matched zero jobs - the site may have changed ({File})", site.Name, site.SourceFile);
            if (added > 0) events.OnJobsAdded();

            // Jobs no longer on the site stay in the list, marked with when that was noticed.
            try
            {
                // An aggregator's search shows only recent jobs: a job leaving it isn't a job taken down.
                var change = site.Aggregator ? new JobStore.PresenceChange(0, 0, "a job search across job boards") : store.UpdatePresence(site.Name, scrape.Listed, scrape.Complete);
                if (change.Removed > 0 || change.Back > 0)
                    logger.LogInformation("{Site}: {Removed} jobs no longer posted, {Back} posted again", site.Name, change.Removed, change.Back);
                else if (change.Skipped is { } why && jobs.Count > 0)
                    logger.LogDebug("{Site}: not checking for removed jobs: {Why}", site.Name, why);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                logger.LogWarning("{Site}: couldn't record removed jobs ({Error}); trying again next poll", site.Name, ex.Message);
            }
            status.Polled(site.Name, added);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status.Stopped();
        }
        catch (PlatformPausedException paused)
        {
            // Its platform was paused while it waited its turn: not a failure of this company. It's checked after the pause.
            status.Stopped();
            var after = paused.Pause.UntilUtc + TimeSpan.FromSeconds(Random.Shared.Next(0, 300));
            _nextRun[site.Name] = after;
            store.SaveSchedule(site.Name, after, null);
            logger.LogInformation("{Site}: not checked, {Message}", site.Name, paused.Message);
        }
        catch (Exception ex)
        {
            logger.LogError("{Site}: scrape failed: {Error}", site.Name, ex.Message);
            status.Failed(site.Name, ex.Message);
            health.Failed(site.Name, ex.Message, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            log.Add($"Failed: {ex.Message}" + (ex is HttpRequestException or TaskCanceledException ? "" : $" ({ex.GetType().Name})"));
            health.Record(site.Name, started, DateTime.UtcNow, false, null, null, null, null, ex.Message, log.ToString());
        }
        finally
        {
            RunLog.End();
        }
    }

    private string ResolvePath(string p) => Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p);
}
