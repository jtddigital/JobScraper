using System.Collections.Concurrent;

namespace JobScraper.Scraping;

/// <summary>
/// Sites hosted by the same job platform (every Workday tenant is a *.myworkdayjobs.com host) share that platform's limits,
/// so they are polled one at a time, and when the platform starts refusing (HTTP 429) the others wait a while instead of
/// piling on more requests.
/// </summary>
public static class HostGroups
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Lanes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> CoolUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a platform is left alone after it refused a request even after retries.</summary>
    public static TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(3);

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

    /// <summary>The platform refused even after retries: leave it alone for <see cref="Cooldown"/>.</summary>
    public static void Refused(string host) => CoolUntil[Key(host)] = DateTime.UtcNow + Cooldown;

    /// <summary>Waits out a cooldown on this host's platform, if one is running.</summary>
    public static async Task WaitIfCoolingAsync(string host, CancellationToken ct)
    {
        if (CoolUntil.TryGetValue(Key(host), out var until) && until > DateTime.UtcNow)
            await Task.Delay(until - DateTime.UtcNow, ct);
    }

    /// <summary>How much longer this host's platform is being left alone, or null.</summary>
    public static TimeSpan? CoolingFor(string host) =>
        CoolUntil.TryGetValue(Key(host), out var until) && until > DateTime.UtcNow ? until - DateTime.UtcNow : null;

    /// <summary>Only for tests.</summary>
    public static void Reset() => CoolUntil.Clear();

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
