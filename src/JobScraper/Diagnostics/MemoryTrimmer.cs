using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace JobScraper.Diagnostics;

/// <summary>
/// Gives memory back when JobScraper goes quiet after doing something (a burst of scraping, an AI run, an export, the page
/// loading the table): one compacting, decommitting garbage collection, SQLite's cached connections closed, and on Windows
/// the working set trimmed (on Linux, free native memory returned with malloc_trim). Between bursts the app idles at a
/// small footprint instead of keeping the peak.
/// </summary>
/// <remarks>
/// Activity is read from the allocation counter, so nothing has to report it: "busy" is more than
/// <see cref="ActivityBytes"/> allocated since the last trim, "quiet" is less than <see cref="QuietBytes"/> allocated in
/// the last <see cref="Check"/>.
/// </remarks>
public sealed class MemoryTrimmer(ILogger<MemoryTrimmer> logger) : BackgroundService
{
    private static readonly TimeSpan Check = TimeSpan.FromSeconds(20);
    private const long ActivityBytes = 4L * 1024 * 1024;
    private const long QuietBytes = 1L * 1024 * 1024;

    private static long _trims;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var atLastTrim = 0L; // starting up counts as activity: trim once things are quiet
        var previous = GC.GetTotalAllocatedBytes();
        using var timer = new PeriodicTimer(Check);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = GC.GetTotalAllocatedBytes();
                var quiet = now - previous < QuietBytes;
                previous = now;
                if (!quiet || now - atLastTrim < ActivityBytes) continue;
                Trim();
                atLastTrim = previous = GC.GetTotalAllocatedBytes();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One full, compacting collection that also returns free memory to the operating system.</summary>
    public void Trim()
    {
        var before = Environment.WorkingSet;
        SqliteConnection.ClearAllPools();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                SetProcessWorkingSetSizeEx(process.Handle, -1, -1, 0);
            }
            else if (OperatingSystem.IsLinux())
            {
                MallocTrim(0);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // not available (e.g. musl libc): the collection above still did most of the work
        }
        Interlocked.Increment(ref _trims);
        logger.LogDebug("Memory trimmed after activity: working set {Before} MB -> {After} MB", before >> 20, Environment.WorkingSet >> 20);
    }

    /// <summary>How many times memory was trimmed since the start.</summary>
    public static long Trims => Interlocked.Read(ref _trims);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nint minimum, nint maximum, uint flags);

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);
}
