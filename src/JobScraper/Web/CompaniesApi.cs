using System.Text.Json;
using System.Text.Json.Nodes;
using JobScraper.Companies;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace JobScraper.Web;

public sealed record CompanySaveRequest(string? Name, string? Json);
public sealed record CompanyNameRequest(string? Name, bool? Enabled);
public sealed record CompanyTestRequest(string? Json);
public sealed record CompanyFindRequest(string? Company, string? Url, string? Hint);
public sealed record CompanyDiagnoseRequest(string? Url, string? Company, bool? UseAi, bool? Add);
public sealed record Issue(string Level, string Text);

/// <summary>The Companies screen: every configured company with its settings, jobs and last runs; adding and changing them.</summary>
public static class CompaniesApi
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/companies", (SiteCatalog catalog, SiteHealth health, IOptions<ScraperOptions> o) => Results.Ok(List(catalog, health, o.Value)));
        api.MapGet("/companies/status", (SiteCatalog catalog, SiteHealth health) => Results.Ok(Status(catalog, health)));

        // The run log: a company's recent runs, and one run's steps and the jobs it added.
        api.MapGet("/companies/runs", (SiteHealth health, string name) => Results.Ok(new { runs = health.RunLog(name) }));
        api.MapGet("/companies/runs/{id:long}", (SiteHealth health, long id) =>
            health.RunDetail(id) is { } d
                ? Results.Ok(new { run = d.Run, site = d.Site, log = d.Log, jobs = d.Jobs, more = d.Run.Added > d.Jobs.Count })
                : Results.NotFound(new { error = "That run is no longer in the log." }));

        api.MapPost("/companies", (SiteCatalog catalog, CompanySaveRequest req) => Change(() =>
        {
            var raw = Parse(req.Json);
            var saved = catalog.Save(raw, string.IsNullOrWhiteSpace(req.Name) ? null : req.Name);
            if (string.IsNullOrWhiteSpace(req.Name) && saved.Enabled) catalog.RequestRun(saved.Name); // a new company: its first run now
            return new { saved = saved.Name };
        }));
        api.MapPost("/companies/enable", (SiteCatalog catalog, CompanyNameRequest req) =>
            Change(() => new { saved = catalog.SetEnabled(req.Name ?? "", req.Enabled ?? true).Name }));
        api.MapPost("/companies/delete", (SiteCatalog catalog, CompanyNameRequest req) =>
            Change(() => new { result = catalog.Delete(req.Name ?? "") }));
        api.MapPost("/companies/restore", (SiteCatalog catalog, CompanyNameRequest req) =>
            Change(() => { catalog.Restore(req.Name ?? ""); catalog.RequestRun(req.Name!.Trim()); return new { restored = req.Name.Trim() }; }));
        api.MapPost("/companies/remove", (SiteCatalog catalog, CompanyNameRequest req) =>
            Change(() => new { result = catalog.Remove(req.Name ?? "") ?? throw new CompanyException("Nothing was saved here for that company.") }));
        api.MapPost("/companies/run", (SiteCatalog catalog, CompanyNameRequest req) => Change(() =>
        {
            var e = catalog.Load().Find(req.Name ?? "") ?? throw new CompanyException("That company no longer exists.");
            if (e.Template is null) throw new CompanyException("Fix its settings first: " + e.Error);
            if (!e.Enabled) throw new CompanyException("It's turned off; turn it on first.");
            catalog.RequestRun(e.Name);
            return new { requested = e.Name };
        }));

        api.MapPost("/companies/test", async (BoardFinder finder, CompanyTestRequest req, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await finder.TrialAsync(Parse(req.Json), ct));
            }
            catch (CompanyException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Free: a job-board URL, a careers page to read, or guessed board names.
        api.MapPost("/companies/find", async (BoardFinder finder, CompanyFindRequest req, CancellationToken ct) =>
        {
            var company = (req.Company ?? "").Trim();
            if (company.Length == 0) return Results.BadRequest(new { error = "Enter the company's name." });
            var found = await finder.FindAsync(company, req.Url, ct);
            return Results.Ok(new { candidates = found.Select(c => Candidate(company, c)) });
        });

        // Diagnose a careers page: what it uses, tried, and added when the answer is clear.
        api.MapPost("/companies/diagnose", async (CompanyDiagnosis diagnosis, CompanyDiagnoseRequest req, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Url)) return Results.BadRequest(new { error = "Enter the address of the company's careers page." });
            try
            {
                var r = await diagnosis.DiagnoseAsync(req.Url, req.Company, req.UseAi ?? false, req.Add ?? false, ct);
                return Results.Ok(new
                {
                    r.Url, r.FinalUrl, r.Company, r.Title, r.Builder, r.Steps, r.Notes, r.Recommended, r.Verdict, r.Outcome, r.Added, r.AiCostUsd, r.AiExplanation,
                    candidates = r.Candidates.Select(c => new
                    {
                        preset = c.Candidate.Preset, vars = c.Candidate.Vars, source = c.Candidate.Source, url = c.Candidate.Url, evidence = c.Candidate.Evidence,
                        json = c.Site.ToJsonString(Pretty), trial = c.Trial, alreadyAs = c.AlreadyAs,
                    }),
                });
            }
            catch (CompanyException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // With AI: Claude searches the web for the job board; its URLs are checked the same way.
        api.MapPost("/companies/find-ai", async (CompanyAi ai, CompanyFindRequest req, CancellationToken ct) =>
        {
            var company = (req.Company ?? "").Trim();
            if (company.Length == 0) return Results.BadRequest(new { error = "Enter the company's name." });
            try
            {
                var r = await ai.FindAsync(company, req.Hint ?? req.Url, ct);
                return Results.Ok(new
                {
                    website = r.Lookup.Website, careersUrl = r.Lookup.CareersUrl, notes = r.Lookup.Notes, boards = r.Lookup.Boards,
                    costUsd = r.CostUsd, model = r.Model, candidates = r.Candidates.Select(c => Candidate(company, c)),
                });
            }
            catch (CompanyException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    private static object Candidate(string company, CheckedCandidate c) => new
    {
        preset = c.Candidate.Preset, vars = c.Candidate.Vars, source = c.Candidate.Source, url = c.Candidate.Url,
        json = BoardFinder.SiteObject(company, c.Candidate).ToJsonString(Pretty), trial = c.Trial,
    };

    private static JsonObject Parse(string? json)
    {
        try
        {
            return TemplateLoader.ParseSiteObject(json ?? "");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new CompanyException("The settings aren't valid JSON: " + ex.Message);
        }
    }

    private static IResult Change(Func<object> change)
    {
        try
        {
            return Results.Ok(change());
        }
        catch (CompanyException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>What's wrong with a company, as the Companies screen lists it.</summary>
    private static List<Issue> Issues(SiteEntry e, SiteRun? run, DateTime? lastRun)
    {
        var issues = new List<Issue>();
        if (e.Error is not null) issues.Add(new Issue("error", "Its settings have a problem: " + e.Error));
        // Its platform refused JobScraper: the company isn't failing on its own, it's waiting out the platform's pause.
        if (e.Enabled && e.Template is not null && HostGroups.PausedForKey(HostGroups.KeyOf(e.Template.Request.Url)) is { } pause)
        {
            issues.Add(new Issue("paused", $"Paused with every {pause.Platform} company: {pause.Reason}. Checked again after the pause."));
            return issues;
        }
        if (run is { Failures: > 0 })
            issues.Add(new Issue("error", $"Last run failed{(run.Failures > 1 ? $" ({run.Failures} times in a row)" : "")}: {run.Error}"));
        else if (e.Enabled && run is { Found: 0 })
            issues.Add(new Issue("nojobs", run.Listed > 0
                ? $"Its last run listed {run.Listed} jobs, but its filters kept none."
                : "Its last run found no jobs: the site may have changed, or has no openings."));
        if (run is { Failures: 0, Complete: false })
            issues.Add(new Issue("info", "The listing stopped at its page limit, so some jobs may be missed (pagination.maxPages)."));
        if (e.Enabled && e.Template is not null && run is null && lastRun is null)
            issues.Add(new Issue("info", "Not run yet."));
        return issues;
    }

    private static string Worst(List<Issue> issues) =>
        issues.Count == 0 ? "ok" : issues.Any(i => i.Level == "error") ? "error" : issues.Any(i => i.Level == "paused") ? "paused"
            : issues.Any(i => i.Level == "warn") ? "warn" : issues.Any(i => i.Level == "nojobs") ? "nojobs" : "info";

    /// <summary>Platforms JobScraper is leaving alone, with how many companies each holds up.</summary>
    private static object Pauses(SiteCatalog catalog) => HostGroups.Active.Select(p => new
    {
        platform = p.Platform, untilUtc = p.UntilUtc, strikes = p.Strikes, botCheck = p.BotCheck, reason = p.Reason,
        companies = catalog.Load().Entries.Count(e => e.Enabled && e.Template is not null &&
                                                     string.Equals(HostGroups.KeyOf(e.Template.Request.Url), p.Platform, StringComparison.OrdinalIgnoreCase)),
    }).ToList();

    /// <summary>
    /// All companies' status in one: "error" when a company that's turned on is failing (or a site file can't be read), else
    /// "warn" when one found no jobs, else "ok" once any has run ("none" before that). Companies turned off don't count.
    /// </summary>
    public static object Status(SiteCatalog catalog, SiteHealth health)
    {
        var snapshot = catalog.Load();
        var runs = health.Runs();
        var schedule = health.Schedule();
        var on = snapshot.Entries.Where(e => e.Enabled).Select(e =>
        {
            runs.TryGetValue(e.Name, out var run);
            schedule.TryGetValue(e.Name, out var sch);
            var issues = Issues(e, run, sch.Last);
            return (Name: e.Company ?? e.Name, Worst: Worst(issues), Ran: run is not null || sch.Last is not null);
        }).ToList();
        var failing = on.Where(c => c.Worst == "error").Select(c => c.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        // Companies with no jobs posted have their own status and don't count here.
        var empty = on.Where(c => c.Worst == "nojobs").Select(c => c.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var paused = on.Count(c => c.Worst == "paused");
        var state = failing.Count > 0 || snapshot.FileErrors.Count > 0 ? "error" : paused > 0 ? "warn" : on.Any(c => c.Ran) ? "ok" : "none";
        return new
        {
            state, companies = on.Count, ok = on.Count(c => c.Worst is "ok" or "info" or "nojobs" && c.Ran), notRun = on.Count(c => !c.Ran),
            failing = failing.Count, noJobs = empty.Count, fileErrors = snapshot.FileErrors.Count,
            failingNames = failing.Take(5), noJobsNames = empty.Take(5), paused, pauses = Pauses(catalog),
        };
    }

    private static object List(SiteCatalog catalog, SiteHealth health, ScraperOptions o)
    {
        var snapshot = catalog.Load();
        var stats = health.JobStats();
        var runs = health.Runs();
        var schedule = health.Schedule();
        var now = DateTime.UtcNow;

        var companies = snapshot.Entries.Select(e =>
        {
            stats.TryGetValue(e.Name, out var st);
            runs.TryGetValue(e.Name, out var run);
            schedule.TryGetValue(e.Name, out var sch);
            var interval = o.IntervalFor(e.Template?.IntervalMinutes ?? e.IntervalMinutes);
            var issues = Issues(e, run, sch.Last);
            return new
            {
                name = e.Name, company = e.Company ?? e.Name, preset = e.Preset ?? (e.Template is { } t ? t.Type : null), enabled = e.Enabled,
                intervalMinutes = interval, source = e.Source, file = e.File, changedHere = e.ChangedHere, error = e.Error,
                json = e.Raw.ToJsonString(Pretty), runRequested = catalog.RunRequested(e.Name),
                jobs = st, run, nextRunUtc = e.Enabled ? sch.Next : null, lastRunUtc = run?.LastRunUtc ?? sch.Last,
                issues, worst = Worst(issues),
            };
        }).ToList();

        var configured = snapshot.Entries.Select(e => e.Name).Concat(snapshot.Deleted.Select(d => d.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = snapshot.Deleted.Select(d =>
        {
            stats.TryGetValue(d.Name, out var st);
            return new { name = d.Name, company = d.Company ?? d.Name, source = d.Source, file = d.File, jobs = st?.Jobs ?? 0, open = st?.Open ?? 0 };
        }).ToList();
        var orphans = stats.Where(kv => !configured.Contains(kv.Key))
            .Select(kv => new { site = kv.Key, jobs = kv.Value.Jobs, open = kv.Value.Open, lastFoundUtc = kv.Value.LastFoundUtc }).OrderBy(x => x.site).ToList();

        long Sum(Func<SiteJobStats, long> f) => stats.Values.Sum(f);
        var summary = new
        {
            companies = companies.Count, on = companies.Count(c => c.enabled), off = companies.Count(c => !c.enabled),
            failing = companies.Count(c => c.worst == "error"), warnings = companies.Count(c => c.worst == "warn"),
            noJobs = companies.Count(c => c.worst == "nojobs"),
            paused = companies.Count(c => c.worst == "paused"), pauses = Pauses(catalog),
            jobs = Sum(s => s.Jobs), open = Sum(s => s.Open), new24h = Sum(s => s.New24h), new7d = Sum(s => s.New7d), high = Sum(s => s.High),
            applied = Sum(s => s.Applied), analyzed = Sum(s => s.Analyzed),
            ranToday = runs.Values.Count(r => r.LastRunUtc > now.AddDays(-1)),
            platforms = companies.GroupBy(c => c.preset ?? "custom").Select(g => new { preset = g.Key, count = g.Count() }).OrderByDescending(x => x.count),
            defaultIntervalMinutes = o.IntervalFor(null), minIntervalMinutes = o.MinIntervalMinutes,
        };
        return new { summary, companies, orphans, deleted, fileErrors = snapshot.FileErrors, presets = catalog.Presets() };
    }
}
