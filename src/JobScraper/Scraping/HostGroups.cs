using System.Collections.Concurrent;

namespace JobScraper.Scraping;

/// <summary>A job platform JobScraper is leaving alone, and why.</summary>
public sealed record PlatformPause(string Platform, DateTime UntilUtc, int Strikes, bool BotCheck, string Reason);

/// <summary>
/// Sites hosted by the same job platform (every Workday tenant is a *.myworkdayjobs.com host) share that platform's limits,
/// so they are polled one at a time. When the platform refuses, all its sites are left alone for a while instead of piling
/// on more requests: <see cref="RateLimitPause"/> after a request still refused (HTTP 429) after retries, and
/// <see cref="BotCheckPause"/> at once when a bot check answers (it isn't retried), doubling each time it happens again
/// right after a pause, up to <see cref="MaxPause"/>. A request that gets through clears the platform's record.
/// </summary>
public static class HostGroups
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Lanes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, PlatformPause> Pauses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>After a request the platform still refused (HTTP 429/423) after retries.</summary>
    public static TimeSpan RateLimitPause { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>After a bot check page (Cloudflare's "Just a moment..."): the platform has decided JobScraper is a bot.</summary>
    public static TimeSpan BotCheckPause { get; set; } = TimeSpan.FromHours(2);

    public static TimeSpan MaxPause { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Raised when a pause starts or a platform's record is cleared (to save them).</summary>
    public static event Action? Changed;

    /// <summary>The platform a host belongs to: its registrable domain (nvidia.wd5.myworkdayjobs.com is myworkdayjobs.com).</summary>
    public static string Key(string host)
    {
        if (System.Net.IPAddress.TryParse(host, out _)) return host;
        var parts = host.TrimEnd('.').ToLowerInvariant().Split('.');
        if (parts.Length <= 2) return string.Join('.', parts);
        // Two-part public suffixes such as co.uk and com.au keep one more label.
        var take = parts[^1].Length == 2 && parts[^2] is "co" or "com" or "org" or "net" or "ac" or "gov" ? 3 : 2;
        return string.Join('.', parts[^Math.Min(take, parts.Length)..]);
    }

    public static string? KeyOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? Key(u.Host) : null;

    /// <summary>Waits for this platform's turn. Dispose the result to let the next site on the platform run.</summary>
    public static async Task<IDisposable> EnterAsync(string? key, CancellationToken ct)
    {
        if (key is null) return Nothing.Instance;
        var lane = Lanes.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await lane.WaitAsync(ct);
        return new Release(lane);
    }

    /// <summary>
    /// The platform refused: leave it alone. A bot check right after an earlier pause (within a day of its end) doubles the
    /// pause. Returns the pause.
    /// </summary>
    public static PlatformPause Pause(string host, bool botCheck, string reason)
    {
        var key = Key(host);
        var now = DateTime.UtcNow;
        var pause = Pauses.AddOrUpdate(key,
            _ => New(1),
            (_, old) => old.UntilUtc > now ? old : New(old.UntilUtc > now - TimeSpan.FromDays(1) ? old.Strikes + 1 : 1));
        Changed?.Invoke();
        return pause;

        PlatformPause New(int strikes)
        {
            var length = botCheck ? BotCheckPause * Math.Pow(2, Math.Min(strikes - 1, 10)) : RateLimitPause;
            if (length > MaxPause) length = MaxPause;
            return new PlatformPause(key, now + length, strikes, botCheck, reason);
        }
    }

    /// <summary>A request to the platform got through: forget its earlier refusals (once its pause is over).</summary>
    public static void Succeeded(string host)
    {
        var key = Key(host);
        if (Pauses.TryGetValue(key, out var p) && p.UntilUtc <= DateTime.UtcNow && Pauses.TryRemove(key, out _)) Changed?.Invoke();
    }

    /// <summary>The pause on this host's platform, while it lasts.</summary>
    public static PlatformPause? PausedFor(string host) =>
        Pauses.TryGetValue(Key(host), out var p) && p.UntilUtc > DateTime.UtcNow ? p : null;

    /// <summary>The pause on a platform key (from <see cref="KeyOf"/>), while it lasts.</summary>
    public static PlatformPause? PausedForKey(string? key) =>
        key is not null && Pauses.TryGetValue(key, out var p) && p.UntilUtc > DateTime.UtcNow ? p : null;

    /// <summary>Every platform's record, ended pauses included (they're kept to double the next one).</summary>
    public static IReadOnlyList<PlatformPause> All => [.. Pauses.Values];

    public static IReadOnlyList<PlatformPause> Active => [.. Pauses.Values.Where(p => p.UntilUtc > DateTime.UtcNow)];

    /// <summary>Puts back the records saved before a restart.</summary>
    public static void Restore(IEnumerable<PlatformPause> saved)
    {
        foreach (var p in saved) Pauses[p.Platform] = p;
    }

    /// <summary>Only for tests.</summary>
    public static void Reset() => Pauses.Clear();

    private sealed class Release(SemaphoreSlim lane) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) lane.Release();
        }
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }
}

/// <summary>A request wasn't sent: its platform is paused after refusing JobScraper.</summary>
public sealed class PlatformPausedException(PlatformPause pause)
    : Exception($"{pause.Platform} is paused until {pause.UntilUtc.ToLocalTime():MMM d, h:mm tt}: {pause.Reason}")
{
    public PlatformPause Pause { get; } = pause;
}
