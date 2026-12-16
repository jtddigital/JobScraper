namespace JobScraper;

/// <summary>What the scraper has done since it started; the web UI shows it so you can see polling is running.</summary>
public sealed class ScraperStatus
{
    private readonly Lock _lock = new();
    private long _polls, _newJobs, _failures;
    private int _running;

    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public DateTime? LastPollUtc { get; private set; }
    public DateTime? NextDueUtc { get; set; }
    public int SitesLoaded { get; set; }
    public int IntervalMinutes { get; set; }

    /// <summary>How often sites are checked: minutes between checks, and how many sites use that schedule.</summary>
    public IReadOnlyDictionary<int, int> Schedules { get; set; } = new Dictionary<int, int>();
    public string? LastSite { get; private set; }
    public string? LastError { get; private set; }

    public void Polling() => Interlocked.Increment(ref _running);

    public void Polled(string site, int newJobs)
    {
        Interlocked.Increment(ref _polls);
        Interlocked.Add(ref _newJobs, newJobs);
        lock (_lock)
        {
            LastPollUtc = DateTime.UtcNow;
            LastSite = site;
        }
        Interlocked.Decrement(ref _running);
    }

    public void Failed(string site, string error)
    {
        Interlocked.Increment(ref _failures);
        lock (_lock)
        {
            LastPollUtc = DateTime.UtcNow;
            LastError = $"{site}: {error}";
        }
        Interlocked.Decrement(ref _running);
    }

    public void Stopped() => Interlocked.Decrement(ref _running);

    /// <summary>How much memory the process uses, in MB: working set, the managed heap, and what the GC has committed.</summary>
    public static object Memory()
    {
        var gc = GC.GetGCMemoryInfo();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        static long Mb(long bytes) => bytes / (1024 * 1024);
        return new
        {
            workingSetMb = Mb(process.WorkingSet64), privateMb = Mb(process.PrivateMemorySize64), heapMb = Mb(gc.HeapSizeBytes),
            fragmentedMb = Mb(gc.FragmentedBytes), committedMb = Mb(gc.TotalCommittedBytes), peakWorkingSetMb = Mb(process.PeakWorkingSet64),
            gcCounts = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
            serverGc = System.Runtime.GCSettings.IsServerGC, concurrentGc = Config("ConcurrentGC"), conserveMemory = Config("GCConserveMem"),
            trims = Diagnostics.MemoryTrimmer.Trims,
        };
    }

    /// <summary>A setting the garbage collector is actually using (from runtimeconfig.json or DOTNET_ environment variables).</summary>
    private static object? Config(string name) => GC.GetConfigurationVariables().TryGetValue(name, out var v) ? v : null;

    public object ToDto()
    {
        lock (_lock)
        {
            return new
            {
                memory = Memory(),
                startedUtc = StartedUtc, lastPollUtc = LastPollUtc, nextDueUtc = NextDueUtc, sitesLoaded = SitesLoaded,
                intervalMinutes = IntervalMinutes, schedules = Schedules.OrderBy(kv => kv.Key).Select(kv => new { minutes = kv.Key, sites = kv.Value }),
                running = Volatile.Read(ref _running), polls = Interlocked.Read(ref _polls),
                newJobs = Interlocked.Read(ref _newJobs), failures = Interlocked.Read(ref _failures), lastSite = LastSite, lastError = LastError,
            };
        }
    }
}
