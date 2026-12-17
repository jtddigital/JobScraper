using JobScraper.Companies;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Scraping;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

/// <summary>The Companies screen's run log: what is recorded, kept and shown for each run.</summary>
public sealed class RunLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jobscraper-tests-" + Guid.NewGuid().ToString("n"));
    private readonly JobDb _db;
    private readonly SiteHealth _health;

    public RunLogTests()
    {
        _db = new JobDb(Path.Combine(_dir, "test.db"));
        _health = new SiteHealth(_db, NullLogger<SiteHealth>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void A_run_shows_the_jobs_it_added_and_its_steps()
    {
        var store = new JobStore(_db, NullLogger<JobStore>.Instance);
        var t0 = DateTime.UtcNow.AddSeconds(-1);
        store.AddNew("Acme", [new JobPosting { Site = "Acme", Id = "1", Title = "QA Lead", Location = "Boston", Url = "https://a/1" }]);
        var t1 = DateTime.UtcNow.AddSeconds(1);
        _health.Record("Acme", t0, t1, true, 5, 5, 1, true, null, "  0.0s  POST acme → 200\n");

        // Another site's job in the same window isn't this run's.
        store.AddNew("Other", [new JobPosting { Site = "Other", Id = "9", Title = "Not this one", Url = "https://o/9" }]);

        var run = Assert.Single(_health.RunLog("acme"));
        Assert.True(run.Ok);
        Assert.Equal(1, run.Added);
        var d = _health.RunDetail(run.Id)!.Value;
        Assert.Equal("QA Lead", Assert.Single(d.Jobs).Title);
        Assert.Contains("POST acme", d.Log);
    }

    [Fact]
    public void A_failed_run_keeps_its_error_and_log()
    {
        _health.Record("Acme", DateTime.UtcNow.AddSeconds(-30), DateTime.UtcNow, false, null, null, null, null,
            "429 Too Many Requests from https://acme/jobs", "  0.3s  POST acme → 429\n  0.3s  Waiting 4.1 s, then try 2 of 4\n");
        var run = Assert.Single(_health.RunLog("Acme"));
        Assert.False(run.Ok);
        Assert.StartsWith("429", run.Error);
        var d = _health.RunDetail(run.Id)!.Value;
        Assert.Empty(d.Jobs);
        Assert.Contains("try 2 of 4", d.Log);
        Assert.Null(_health.RunDetail(run.Id + 1000));
    }

    [Fact]
    public void Old_runs_are_trimmed_and_only_recent_successes_keep_their_steps()
    {
        var start = DateTime.UtcNow.AddDays(-10);
        for (var i = 0; i < SiteHealth.RunsKept + 5; i++)
        {
            var ok = i % 7 != 3;
            _health.Record("Acme", start.AddMinutes(i * 60), start.AddMinutes(i * 60 + 1), ok, ok ? 10 : null, ok ? 10 : null, 0, true,
                ok ? null : "boom", $"run {i}\n");
        }
        var runs = _health.RunLog("Acme");
        Assert.Equal(SiteHealth.RunsKept, runs.Count);
        Assert.True(runs[0].StartedUtc > runs[^1].StartedUtc, "newest first");

        var withLog = runs.Where(r => _health.RunDetail(r.Id)!.Value.Log is not null).ToList();
        Assert.All(runs.Where(r => !r.Ok), r => Assert.Contains(r, withLog));
        Assert.Equal(SiteHealth.OkLogsKept, withLog.Count(r => r.Ok));
        Assert.Equal(runs.Where(r => r.Ok).Take(SiteHealth.OkLogsKept).Select(r => r.Id), withLog.Where(r => r.Ok).Select(r => r.Id));
    }

    [Fact]
    public async Task The_log_follows_the_run_through_awaits_and_stops_after_it()
    {
        Assert.Null(RunLog.Current);
        string text;
        async Task Run()
        {
            var log = RunLog.Begin();
            RunLog.Write("first");
            await Task.Delay(10);
            await Task.Run(() => RunLog.Write("from another thread"));
            text = log.ToString();
            RunLog.End();
        }
        text = "";
        await Run();
        Assert.Contains("first", text);
        Assert.Contains("from another thread", text);
        Assert.Null(RunLog.Current);
        RunLog.Write("nowhere"); // no run: ignored
    }

    [Fact]
    public void A_long_log_is_capped()
    {
        var log = new RunLog();
        for (var i = 0; i < RunLog.MaxLines + 25; i++) log.Add("line " + i);
        var text = log.ToString();
        Assert.Contains("25 more lines not kept", text);
        Assert.DoesNotContain("line " + (RunLog.MaxLines + 1), text);
    }
}
