using JobScraper.Matching;
using JobScraper.Web;
using Microsoft.Extensions.Options;

namespace JobScraper.Automation;

/// <summary>
/// Screens the titles of new jobs automatically, when that's turned on: shortly after the scraper records new jobs (so one
/// run covers a burst of sites), it rates every title that has never been screened, as "Screen new titles" does. It never
/// redoes titles screened with an earlier resume or context, and a daily spending limit and a per-run cap keep it cheap.
/// </summary>
public sealed class AutoScreener(
    AutomationStore store,
    AiRunner runner,
    JobEvents events,
    IServiceProvider services,
    IOptions<AiOptions> aiOptions,
    ILogger<AutoScreener> logger) : BackgroundService
{
    /// <summary>How long to wait after new jobs arrive, so the rest of a polling burst can join the same run.</summary>
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(45);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _lock = new();
    private bool _running;
    private int _runningTitles;
    private DateTime? _lastRunUtc, _retryAfterUtc;
    private int _lastTitles;
    private double? _lastCostUsd;
    private string? _lastError, _paused;
    private DateOnly _day = DateOnly.FromDateTime(DateTime.Now);
    private int _todayTitles;
    private double _todayCostUsd;

    /// <summary>A run is in progress (runs from the web UI wait for it).</summary>
    public bool Running
    {
        get { lock (_lock) return _running; }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        events.JobsAdded += Wake;
        store.Changed += s =>
        {
            if (!s.AutoScreen) return;
            lock (_lock) _retryAfterUtc = null; // turned on again: try right away
            Wake();
        };
        return base.StartAsync(cancellationToken);
    }

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // already woken
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); // let the scraper and the web UI start first
            while (!stoppingToken.IsCancellationRequested)
            {
                if (store.Current.AutoScreen && ReadyToRun())
                {
                    if (services.GetService<AiTaskManager>()?.Current is { State: "running" })
                    {
                        // A run from the web UI is going; try again when it's likely done.
                        await _wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
                        continue;
                    }
                    await RunOnceAsync(stoppingToken);
                }

                // New jobs wake it; otherwise it looks again now and then (e.g. after the daily limit resets).
                if (await _wake.WaitAsync(TimeSpan.FromMinutes(15), stoppingToken))
                    await Task.Delay(QuietPeriod, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private bool ReadyToRun()
    {
        lock (_lock)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (today != _day)
            {
                _day = today;
                _todayTitles = 0;
                _todayCostUsd = 0;
            }
            return _retryAfterUtc is not { } retry || DateTime.UtcNow >= retry;
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var o = aiOptions.Value;
        AiSession s;
        try
        {
            s = runner.Open();
        }
        catch (AiSetupException ex)
        {
            SetPaused($"Waiting: {ex.Message}");
            return;
        }

        TitlePlan plan;
        try
        {
            plan = runner.PlanTitles(s, new AiFilter(OnlyNew: true), redo: false, limit: Math.Max(1, o.AutoScreenMaxTitles));
            if (plan.Titles.Count == 0)
            {
                SetPaused(null);
                // New jobs whose titles were screened before only need the saved results written in (no AI calls).
                if (plan.CachedBlank > 0)
                {
                    AiRunner.Apply(s.Csv, s.Cache, s.Profile.Hash);
                    events.OnResultsWritten();
                }
                return;
            }
        }
        catch (IOException ex)
        {
            lock (_lock) _lastError = $"Couldn't read or write {Path.GetFileName(s.Csv)}: {ex.Message}";
            return;
        }

        double spent;
        lock (_lock) spent = _todayCostUsd;
        if (spent + (plan.Estimate.HighUsd ?? 0) > o.AutoScreenDailyLimitUsd)
        {
            SetPaused($"Paused for today: screening {plan.Titles.Count:N0} more titles could pass the ${o.AutoScreenDailyLimitUsd:0.00} daily limit " +
                      "(Ai:AutoScreenDailyLimitUsd in appsettings.json). It continues tomorrow, or use Screen new titles.");
            return;
        }

        SetPaused(null);
        lock (_lock)
        {
            _running = true;
            _runningTitles = plan.Titles.Count;
        }
        var progress = new LastLineProgress();
        try
        {
            logger.LogInformation("Screening {Count} new titles automatically", plan.Titles.Count);
            var result = await runner.ScreenTitlesAsync(s, plan, progress, ct);
            lock (_lock)
            {
                _lastRunUtc = DateTime.UtcNow;
                _lastTitles = result.Done;
                _lastCostUsd = result.CostUsd;
                _todayTitles += result.Done;
                _todayCostUsd += result.CostUsd ?? 0;
                _lastError = result.StoppedAfterFirstFailure
                    ? $"{progress.FirstFailure ?? "The first request failed."} {AiRunner.FirstFailureHint}"
                    : result.ApplyError ?? (result.Failed > 0 ? $"{result.Failed} batch(es) failed; they're retried next time." : null);
                // A failing first request is usually credentials or the network: don't retry on every new job.
                _retryAfterUtc = result.StoppedAfterFirstFailure ? DateTime.UtcNow.AddMinutes(30) : null;
            }
            logger.LogInformation("Screened {Count} new titles automatically. {Usage}", result.Done, result.Usage);
        }
        finally
        {
            lock (_lock) _running = false;
        }
    }

    private void SetPaused(string? reason)
    {
        lock (_lock)
        {
            if (reason is not null && reason != _paused) logger.LogWarning("Automatic title screening: {Reason}", reason);
            _paused = reason;
        }
    }

    public object Status()
    {
        lock (_lock)
        {
            return new
            {
                running = _running, runningTitles = _running ? _runningTitles : 0, lastRunUtc = _lastRunUtc, lastTitles = _lastTitles,
                lastCostUsd = _lastCostUsd, todayTitles = _todayTitles, todayCostUsd = _todayCostUsd,
                dailyLimitUsd = aiOptions.Value.AutoScreenDailyLimitUsd, paused = _paused, lastError = _lastError, retryAfterUtc = _retryAfterUtc,
            };
        }
    }

    /// <summary>Keeps the first failure a run logged, to show why it stopped.</summary>
    private sealed class LastLineProgress : IAiProgress
    {
        public string? FirstFailure { get; private set; }

        public void Log(string line)
        {
            if (FirstFailure is null && line.Contains("failed", StringComparison.OrdinalIgnoreCase)) FirstFailure = line;
        }

        public void Report(int done, int total)
        {
        }
    }
}
