using System.Text.Json.Nodes;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JobScraper.Tests;

public sealed class SchedulerTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jobscraper-sched-{Guid.NewGuid():N}.db");
    private readonly JobDb _db;

    public SchedulerTests() => _db = new JobDb(_dbPath);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(_dbPath) + "*")) File.Delete(f);
    }

    private SiteScheduler Scheduler() =>
        new(new JobStore(_db, NullLogger<JobStore>.Instance), _db, Options.Create(new ScraperOptions()), NullLogger<SiteScheduler>.Instance);

    private static SiteTemplate Site(string name, string host) => TemplateLoader.Resolve(new JsonObject
    {
        ["name"] = name, ["type"] = "json", ["request"] = new JsonObject { ["url"] = $"https://{host}/jobs" }, ["items"] = "jobs",
        ["fields"] = new JsonObject { ["id"] = "id", ["title"] = "title" },
    }, new Dictionary<string, JsonObject>(), "test");

    // 12 Workday tenants, 6 Greenhouse boards, 2 one-off sites: all on the default 12 h interval.
    private static List<SiteTemplate> Sites() =>
    [
        .. Enumerable.Range(0, 12).Select(i => Site($"WD{i}", $"t{i}.wd5.myworkdayjobs.com")),
        .. Enumerable.Range(0, 6).Select(i => Site($"GH{i}", "boards-api.greenhouse.io")),
        Site("Solo A", "careers.a.com"), Site("Solo B", "careers.b.com"),
    ];

    [Fact]
    public void Spreading_keeps_each_platforms_companies_apart_and_interleaves_platforms()
    {
        var s = Scheduler();
        var now = new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
        s.Update(Sites(), now); // the first start with these rules spreads everything
        var plan = s.Snapshot();
        Assert.Equal(20, plan.Count);
        Assert.All(plan, p => Assert.InRange(p.NextUtc, now, now.AddHours(12)));

        // Each platform's companies are exactly its interval divided among them apart (on the 12 h cycle).
        foreach (var platform in plan.GroupBy(p => p.Platform).Where(g => g.Count() > 1))
        {
            var times = platform.Select(p => p.NextUtc).Order().ToList();
            var ideal = TimeSpan.FromMinutes(720.0 / times.Count);
            foreach (var (a, b) in times.Zip(times.Skip(1)))
                Assert.InRange((b - a).TotalMinutes, ideal.TotalMinutes - 0.01, ideal.TotalMinutes + 0.01);
            var wrap = times[0].AddHours(12) - times[^1];
            Assert.InRange(wrap.TotalMinutes, ideal.TotalMinutes - 0.01, ideal.TotalMinutes + 0.01);
        }
        // Platforms don't all start at once.
        Assert.True(plan.GroupBy(p => p.Platform).Select(g => g.Min(p => p.NextUtc)).Distinct().Count() > 1);
    }

    [Fact]
    public void A_company_waits_when_its_platform_was_just_checked_but_check_now_doesnt()
    {
        var s = Scheduler();
        var now = new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
        s.Update(Sites(), now);
        Assert.True(s.TryStart("WD0", now, out _));
        Assert.False(s.TryStart("WD1", now.AddMinutes(1), out var deferred));
        var gap = s.MinGap("myworkdayjobs.com");
        Assert.Equal(TimeSpan.FromMinutes(30), gap * 2); // 12 tenants on 12 h: 60 min apart ideally, at least 30 (capped at 15)
        Assert.True(deferred >= now + TimeSpan.FromMinutes(15));
        Assert.True(s.TryStart("GH0", now.AddMinutes(1), out _)); // another platform isn't held back

        s.RunNow("WD2", now.AddMinutes(2));
        Assert.True(s.TryStart("WD2", now.AddMinutes(2), out _));
        Assert.Equal(now.AddMinutes(2).AddHours(12), s.NextFor("WD2"));
    }

    [Fact]
    public void A_new_company_goes_where_its_platform_has_the_most_room()
    {
        var s = Scheduler();
        var now = new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
        var sites = Sites();
        s.Update(sites, now);
        var before = s.Snapshot().ToDictionary(p => p.Name, p => p.NextUtc);
        s.Update([.. sites, Site("WD new", "new.wd1.myworkdayjobs.com")], now);
        var plan = s.Snapshot();
        Assert.All(plan.Where(p => p.Name != "WD new"), p => Assert.Equal(before[p.Name], p.NextUtc)); // nobody else moved
        var added = plan.Single(p => p.Name == "WD new").NextUtc;
        var closest = plan.Where(p => p.Platform == "myworkdayjobs.com" && p.Name != "WD new").Min(p => Math.Abs((p.NextUtc - added).TotalMinutes));
        Assert.True(closest >= 20, $"placed {closest} min from another Workday company");
    }
}
