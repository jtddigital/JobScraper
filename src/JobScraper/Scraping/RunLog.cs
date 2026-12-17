using System.Diagnostics;
using System.Text;

namespace JobScraper.Scraping;

/// <summary>
/// A step-by-step record of one scheduled scrape (requests, answers, retries, bot checks, pages read, errors), kept with
/// the run so the Companies screen can show what was attempted. The scraper and the HTTP handlers write to the log of
/// the run they're part of (<see cref="Current"/>); outside a run (trying settings, the command line) there is none.
/// </summary>
public sealed class RunLog
{
    private static readonly AsyncLocal<RunLog?> Active = new();

    /// <summary>Lines kept; after that only the count of what was left out.</summary>
    public const int MaxLines = 400;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<string> _lines = [];
    private int _dropped;

    public static RunLog? Current => Active.Value;

    /// <summary>Starts a log for the current async flow (a site's run) and everything it calls.</summary>
    public static RunLog Begin()
    {
        var log = new RunLog();
        Active.Value = log;
        return log;
    }

    public static void End() => Active.Value = null;

    /// <summary>Adds a line to the current run's log, if there is one.</summary>
    public static void Write(string text) => Current?.Add(text);

    public void Add(string text)
    {
        var line = $"{_clock.Elapsed.TotalSeconds,6:0.0}s  {text}";
        lock (_lines)
        {
            if (_lines.Count < MaxLines) _lines.Add(line);
            else _dropped++;
        }
    }

    public override string ToString()
    {
        lock (_lines)
        {
            var sb = new StringBuilder();
            foreach (var l in _lines) sb.Append(l).Append('\n');
            if (_dropped > 0) sb.Append($"… {_dropped} more lines not kept\n");
            return sb.ToString();
        }
    }

    /// <summary>A URL shortened for the log: host and path, without a long query.</summary>
    public static string Short(Uri uri)
    {
        var s = uri.Host + uri.PathAndQuery;
        return s.Length > 140 ? s[..140] + "…" : s;
    }
}
