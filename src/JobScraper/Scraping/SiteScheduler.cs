using System.Collections.Concurrent;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Templates;
using Microsoft.Extensions.Options;

namespace JobScraper.Scraping;

/// <summary>One company on the schedule.</summary>
public sealed record ScheduledSite(string Name, string Platform, int IntervalMinutes, DateTime NextUtc);

/// <summary>
/// When each company is checked, spread so that companies on the same job platform (every Workday tenant is
/// myworkdayjobs.com, every iCIMS portal icims.com…) are checked as far apart as possible, with no list of platforms
/// written anywhere: a platform's spacing comes from how many of its companies there are and how often each is checked.
/// <list type="bullet">
/// <item>Spreading out places each platform's companies evenly over the check interval, interleaved with the other
/// platforms (a platform with N companies on a 12 h interval gets one every 12/N h).</item>
/// <item>A company that's due waits when another company on its platform started less than half that spacing ago
/// (<see cref="TryStart"/>), so drift, restarts and pauses ending can't line them up back to back.</item>
/// <item>A new company goes where its platform has the biggest gap, without moving the others.</item>
/// </list>
/// A company moved by hand keeps its new time (and its next checks follow from it); "Check now" isn't held back.
/// </summary>
public sealed class SiteScheduler(JobStore store, JobDb db, IOptions<ScraperOptions> options, ILogger<SiteScheduler> logger)
{
    /// <summary>Bumped when the spreading rules change: the first start with new rules spreads everything once.</summary>
    private const string VersionSetting = "schedule_version";
    private const string Version = "2";

    private readonly ConcurrentDictionary<string, DateTime> _next = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastStart = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _runNow = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    private Dictionary<string, (string Platform, int Interval)> _sites = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public static string PlatformOf(SiteTemplate t) => HostGroups.KeyOf(t.Request.Url) ?? t.Name;

    /// <summary>The companies to schedule now (the enabled ones); new ones are placed, and the first start with new rules spreads all.</summary>
    public void Update(IReadOnlyList<SiteTemplate> enabled, DateTime now)
    {
        var o = options.Value;
        lock (_lock)
        {
            if (!_loaded)
            {
                foreach (var (site, due) in store.LoadSchedule()) _next[site] = due;
                _loaded = true;
            }
            _sites = enabled.ToDictionary(s => s.Name, s => (PlatformOf(s), o.IntervalFor(s.IntervalMinutes)), StringComparer.OrdinalIgnoreCase);
            if (db.GetSetting(VersionSetting) != Version && _sites.Count > 0)
            {
                Spread(now);
                db.SetSetting(VersionSetting, Version);
                return;
            }
            foreach (var (name, (platform, interval)) in _sites)
                if (!_next.ContainsKey(name)) Place(name, platform, interval, now);
        }
    }

    /// <summary>Ideal time between two companies on a platform: its companies' interval divided among them.</summary>
    public TimeSpan Spacing(string platform)
    {
        var same = _sites.Values.Where(s => s.Platform == platform).ToList();
        if (same.Count == 0) return TimeSpan.Zero;
        return TimeSpan.FromMinutes(same.Average(s => s.Interval) / same.Count);
    }

    /// <summary>The least time between the starts of two companies on one platform: half the ideal spacing, at most 15 minutes.</summary>
    public TimeSpan MinGap(string platform)
    {
        var half = Spacing(platform) / 2;
        return half > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : half;
    }

    public DateTime? NextFor(string name) => _next.TryGetValue(name, out var d) ? d : null;

    public bool IsDue(string name, DateTime now) => !_next.TryGetValue(name, out var d) || d <= now;

    /// <summary>
    /// A due company may start unless another company on its platform started too recently; then it's moved to when the gap
    /// is reached (and false is returned). When it starts, its next check is one interval later.
    /// </summary>
    public bool TryStart(string name, DateTime now, out DateTime? deferredTo)
    {
        deferredTo = null;
        if (!_sites.TryGetValue(name, out var s)) return false;
        lock (_lock)
        {
            var forced = _runNow.TryRemove(name, out _);
            if (!forced && _lastStart.TryGetValue(s.Platform, out var last) && now - last < MinGap(s.Platform))
            {
                var at = last + MinGap(s.Platform) + TimeSpan.FromSeconds(Random.Shared.Next(0, 20));
                _next[name] = at;
                store.SaveSchedule(name, at, null);
                deferredTo = at;
                return false;
            }
            _lastStart[s.Platform] = now;
            var next = now + TimeSpan.FromMinutes(s.Interval);
            _next[name] = next;
            store.SaveSchedule(name, next, now);
            return true;
        }
    }

    /// <summary>Puts a company off (its platform is paused, say) to <paramref name="at"/>.</summary>
    public void Postpone(string name, DateTime at)
    {
        _next[name] = at;
        store.SaveSchedule(name, at, null);
    }

    /// <summary>"Check now": due at once, and not held back by its platform's spacing.</summary>
    public void RunNow(string name, DateTime now)
    {
        _runNow[name] = 0;
        _next[name] = now;
    }

    /// <summary>Moves a company's next check by hand (within its interval twice over, not in the past).</summary>
    public DateTime Move(string name, DateTime atUtc, DateTime now)
    {
        if (!_sites.TryGetValue(name, out var s)) throw new ArgumentException("That company isn't checked (it may be turned off).");
        if (atUtc < now) atUtc = now;
        var latest = now + TimeSpan.FromMinutes(s.Interval * 2);
        if (atUtc > latest) atUtc = latest;
        _next[name] = atUtc;
        store.SaveSchedule(name, atUtc, null);
        return atUtc;
    }

    /// <summary>The schedule as it stands, soonest first.</summary>
    public IReadOnlyList<ScheduledSite> Snapshot()
    {
        lock (_lock)
            return [.. _sites.Select(kv => new ScheduledSite(kv.Key, kv.Value.Platform, kv.Value.Interval, _next.TryGetValue(kv.Key, out var d) ? d : DateTime.UtcNow))
                .OrderBy(s => s.NextUtc)];
    }

    /// <summary>
    /// Spreads every company out over its interval, starting from <paramref name="now"/>: each platform's companies take
    /// evenly spaced times (company k of N at (k + ½)/N of the way), shifted by an offset of the platform's own so platforms
    /// don't all start together. Companies on different platforms may share a moment: they're different servers.
    /// </summary>
    public void Spread(DateTime now)
    {
        lock (_lock)
        {
            foreach (var group in _sites.GroupBy(kv => kv.Value.Interval))
            {
                var interval = TimeSpan.FromMinutes(group.Key);
                foreach (var p in group.GroupBy(kv => kv.Value.Platform))
                {
                    var list = p.OrderBy(kv => _next.TryGetValue(kv.Key, out var d) ? d : DateTime.MaxValue).ToList();
                    var phase = (StableHash(p.Key) % 1000) / 1000.0 / list.Count; // within one spacing: keeps the spacing exact
                    for (var k = 0; k < list.Count; k++)
                    {
                        var at = now + interval * (((k + 0.5) / list.Count + phase) % 1.0);
                        _next[list[k].Key] = at;
                        store.SaveSchedule(list[k].Key, at, null);
                    }
                }
            }
            logger.LogInformation("Spread {Count} companies over their check intervals", _sites.Count);
        }
    }

    /// <summary>A new company: the time in its first interval farthest from its platform's other checks (and from any check).</summary>
    private void Place(string name, string platform, int intervalMinutes, DateTime now)
    {
        var same = _next.Where(kv => _sites.TryGetValue(kv.Key, out var s) && s.Platform == platform && kv.Key != name).Select(kv => kv.Value).ToList();
        var all = _next.Where(kv => kv.Key != name).Select(kv => kv.Value).ToList();
        var best = now;
        var bestScore = double.MinValue;
        var step = Math.Max(1, intervalMinutes / 240); // at most 240 candidate times
        for (var m = 1; m < intervalMinutes; m += step)
        {
            var t = now.AddMinutes(m);
            double Dist(List<DateTime> times) => times.Count == 0 ? intervalMinutes : times.Min(x => Circular(t, x, intervalMinutes));
            var score = Dist(same) * 10 + Dist(all);
            if (score > bestScore) (best, bestScore) = (t, score);
        }
        _next[name] = best;
        store.SaveSchedule(name, best, null);
    }

    /// <summary>Minutes between two times on a cycle of <paramref name="cycle"/> minutes.</summary>
    private static double Circular(DateTime a, DateTime b, int cycle)
    {
        var d = Math.Abs((a - b).TotalMinutes) % cycle;
        return Math.Min(d, cycle - d);
    }

    private static int StableHash(string s)
    {
        unchecked
        {
            var h = 17;
            foreach (var c in s) h = h * 31 + c;
            return h & 0x7fffffff;
        }
    }
}
