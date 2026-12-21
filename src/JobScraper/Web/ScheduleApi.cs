using JobScraper.Companies;
using JobScraper.Scraping;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace JobScraper.Web;

public sealed record ScheduleMoveRequest(string? Name, DateTime? At);

/// <summary>The check schedule: every company's next check, by platform, with moving and spreading.</summary>
public static class ScheduleApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/schedule", (SiteScheduler scheduler, SiteCatalog catalog, SiteHealth health) => Results.Ok(State(scheduler, catalog, health)));
        api.MapPost("/schedule/move", (SiteScheduler scheduler, SiteCatalog catalog, SiteHealth health, ScheduleMoveRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name) || req.At is not { } at) return Results.BadRequest(new { error = "Say which company and when." });
            try
            {
                var moved = scheduler.Move(req.Name, at.ToUniversalTime(), DateTime.UtcNow);
                return Results.Ok(new { moved, state = State(scheduler, catalog, health) });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        api.MapPost("/schedule/spread", (SiteScheduler scheduler, SiteCatalog catalog, SiteHealth health) =>
        {
            scheduler.Spread(DateTime.UtcNow);
            return Results.Ok(State(scheduler, catalog, health));
        });
    }

    private static object State(SiteScheduler scheduler, SiteCatalog catalog, SiteHealth health)
    {
        var now = DateTime.UtcNow;
        var entries = catalog.Load().Entries.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var last = health.Schedule();
        var plan = scheduler.Snapshot();
        var items = plan.Select(p =>
        {
            entries.TryGetValue(p.Name, out var e);
            last.TryGetValue(p.Name, out var l);
            var pause = HostGroups.PausedForKey(p.Platform);
            return new
            {
                name = p.Name, company = e?.Company ?? p.Name, preset = e?.Preset ?? e?.Template?.Type, platform = p.Platform,
                intervalMinutes = p.IntervalMinutes, nextUtc = p.NextUtc < now ? now : p.NextUtc, lastUtc = l.Last,
                due = p.NextUtc <= now, pausedUntil = pause?.UntilUtc,
            };
        }).ToList();
        var platforms = plan.GroupBy(p => p.Platform).Select(g =>
        {
            var times = g.Select(p => p.NextUtc).Order().ToList();
            var closest = times.Count < 2 ? (double?)null : times.Zip(times.Skip(1), (a, b) => (b - a).TotalMinutes).Min();
            return new
            {
                platform = g.Key, companies = g.Count(), intervalMinutes = (int)g.Average(p => p.IntervalMinutes),
                spacingMinutes = scheduler.Spacing(g.Key).TotalMinutes, minGapMinutes = scheduler.MinGap(g.Key).TotalMinutes,
                closestMinutes = closest, pausedUntil = HostGroups.PausedForKey(g.Key)?.UntilUtc,
            };
        }).OrderByDescending(p => p.companies).ThenBy(p => p.platform).ToList();
        return new { nowUtc = now, items, platforms, next24h = plan.Count(p => p.NextUtc < now.AddHours(24)) };
    }
}
