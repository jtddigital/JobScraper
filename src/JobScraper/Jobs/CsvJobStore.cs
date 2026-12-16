using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JobScraper.Jobs;

/// <summary>
/// The jobs CSV: one row per job ever seen, appended as jobs are found. On startup the file is read so jobs are never
/// written twice, even across restarts. Columns are addressed by name, so they can be reordered or extended by hand.
/// </summary>
/// <remarks>
/// <para>DaysSincePosted is the job's age when it was recorded (as of FirstSeenUtc), so FirstSeenUtc minus DaysSincePosted
/// is the posting date. A value like "30+" means the site only said "30+ days ago".</para>
/// <para>ShortList is yours to edit; the AI columns are filled by the <c>screen-titles</c> and <c>analyze</c> commands.</para>
/// </remarks>
public sealed partial class CsvJobStore
{
    public static readonly string[] BaseColumns =
        ["FirstSeenUtc", "Site", "JobId", "Title", "Company", "Location", "Department", "Url", "DaysSincePosted"];

    /// <summary>Edited by the user: any value except blank / n / no / 0 / false puts the job on the short list.</summary>
    public const string ShortListColumn = "ShortList";

    public static readonly string[] TitleColumns = ["TitleMatch", "TitleReason"];

    public static readonly string[] AnalysisColumns =
    [
        "ResumeFit", "ResumeRelevance", "ResumeRationale", "ContextFit", "ContextRelevance", "ContextRationale",
        "Summary", "Seniority", "WorkMode", "Salary", "KeyRequirements", "AnalyzedUtc",
    ];

    /// <summary>When the scraper noticed the job was no longer on its site (blank while it's still posted).</summary>
    public const string RemovedColumn = "RemovedUtc";

    public static IEnumerable<string> AllColumns => [.. BaseColumns, RemovedColumn, ShortListColumn, .. TitleColumns, .. AnalysisColumns];

    /// <summary>A job must be missing from this many complete listings in a row before it's marked removed.</summary>
    public const int MissesBeforeRemoved = 2;

    /// <summary>One recorded job, for noticing when it leaves its site.</summary>
    private sealed class Tracked(string[] keys, bool removed)
    {
        public string[] Keys { get; } = keys;
        public bool Removed { get; set; } = removed;
        public int Misses { get; set; }
    }

    private readonly Dictionary<string, List<Tracked>> _bySite = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _suspicious = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;

    private readonly string _path;
    private readonly HashSet<string> _seen = [];
    private readonly Lock _lock = new();

    public CsvJobStore(string path, ILogger<CsvJobStore> logger)
    {
        _path = Path.GetFullPath(path);
        _logger = logger;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        if (!File.Exists(_path))
        {
            File.WriteAllText(_path, CsvTable.FormatRow(AllColumns) + Environment.NewLine, new UTF8Encoding(true));
            logger.LogInformation("Created {Path}", _path);
            return;
        }

        CsvTable table;
        using (CsvLock.Acquire(_path))
        {
            table = CsvTable.Read(_path);
            var upgraded = UpgradeColumns(table, logger);
            if (upgraded is not null)
            {
                Backup(upgraded);
                table.WriteAtomically(_path);
                logger.LogInformation("Upgraded {Path}: {Change}", _path, upgraded);
            }
        }

        foreach (var row in table.Rows)
        {
            var keys = KeysOf(table, row).ToArray();
            foreach (var key in keys) _seen.Add(key);
            Track(table.Get(row, "Site"), keys, removed: table.Get(row, RemovedColumn).Length > 0);
        }
        logger.LogInformation("Loaded {Count} known jobs from {Path}", table.Rows.Count, _path);
    }

    public string FilePath => _path;

    public bool IsKnown(JobPosting job)
    {
        lock (_lock) return Known(job);
    }

    private bool Known(JobPosting job) => _seen.Contains(job.DedupeKey) || (UrlKey(job.Site, job.Url) is { } k && _seen.Contains(k));

    /// <summary>Appends jobs not seen before and returns the ones that were new.</summary>
    public IReadOnlyList<JobPosting> AddNew(IEnumerable<JobPosting> jobs)
    {
        lock (_lock)
        {
            var added = jobs.Where(j => !Known(j) && _seen.Add(j.DedupeKey)).ToList();
            if (added.Count == 0) return added;

            var now = DateTimeOffset.UtcNow;
            var stamp = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            try
            {
                using (CsvLock.Acquire(_path))
                {
                    // Lay rows out in the file's current column order (it may have been reordered or extended by hand).
                    var layout = new CsvTable(CsvTable.ReadHeader(_path));
                    var sb = new StringBuilder();
                    foreach (var j in added)
                        sb.AppendLine(CsvTable.FormatRow(layout.NewRow(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["FirstSeenUtc"] = stamp, ["Site"] = j.Site, ["JobId"] = j.Id, ["Title"] = j.Title, ["Company"] = j.Company,
                            ["Location"] = j.Location, ["Department"] = j.Department, ["Url"] = j.Url,
                            ["DaysSincePosted"] = PostedAge.DaysSince(j.Posted, now),
                        })));
                    CsvTable.Retry(() => File.AppendAllText(_path, sb.ToString()));
                }
                foreach (var j in added)
                    Track(j.Site, UrlKey(j.Site, j.Url) is { } k ? [j.DedupeKey, k] : [j.DedupeKey], removed: false);
                return added;
            }
            catch
            {
                foreach (var j in added) _seen.Remove(j.DedupeKey); // let the next poll retry them
                throw;
            }
        }
    }

    private void Track(string site, string[] keys, bool removed)
    {
        if (!_bySite.TryGetValue(site, out var list)) _bySite[site] = list = [];
        list.Add(new Tracked(keys, removed));
    }

    /// <summary>What a poll changed: jobs newly marked removed, jobs back on the site, or why nothing was checked.</summary>
    public sealed record PresenceChange(int Removed, int Back, string? Skipped);

    /// <summary>
    /// Compares a site's recorded jobs with what it lists now. A job missing from <see cref="MissesBeforeRemoved"/> complete
    /// listings in a row gets <see cref="RemovedColumn"/> set; a removed job that's listed again has it cleared. Nothing is
    /// marked when the listing may be incomplete (it stopped at its page limit, or listed nothing), and when more than half of
    /// a site's jobs vanish at once (usually a site or template problem) that has to be seen three times first.
    /// Throws IOException when the CSV can't be written (the change is tried again next poll).
    /// </summary>
    public PresenceChange UpdatePresence(string site, IReadOnlyList<JobPosting> listed, bool complete)
    {
        if (!complete) return new PresenceChange(0, 0, "the listing stopped at its page limit");
        if (listed.Count == 0) return new PresenceChange(0, 0, "the site listed no jobs");
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in listed)
        {
            present.Add(j.DedupeKey);
            if (UrlKey(j.Site, j.Url) is { } k) present.Add(k);
        }

        lock (_lock)
        {
            if (!_bySite.TryGetValue(site, out var rows)) return new PresenceChange(0, 0, null);
            var active = rows.Where(r => !r.Removed).ToList();
            var missing = new List<Tracked>();
            var back = new List<Tracked>();
            foreach (var r in rows)
            {
                var listedNow = r.Keys.Any(present.Contains);
                if (listedNow)
                {
                    r.Misses = 0;
                    if (r.Removed) back.Add(r);
                }
                else if (!r.Removed) missing.Add(r);
            }

            if (missing.Count >= 10 && missing.Count * 2 > active.Count)
            {
                var times = _suspicious[site] = _suspicious.GetValueOrDefault(site) + 1;
                if (times < 3)
                    return new PresenceChange(0, 0,
                        $"{missing.Count:N0} of {active.Count:N0} jobs vanished at once; waiting to see that again before marking them removed");
            }
            else _suspicious.Remove(site);

            var remove = missing.Where(r => ++r.Misses >= MissesBeforeRemoved).ToList();
            if (remove.Count == 0 && back.Count == 0) return new PresenceChange(0, 0, null);

            var removeKeys = remove.SelectMany(r => r.Keys).ToHashSet(StringComparer.Ordinal);
            var backKeys = back.SelectMany(r => r.Keys).ToHashSet(StringComparer.Ordinal);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            using (CsvLock.Acquire(_path))
            {
                var table = CsvTable.Read(_path);
                table.EnsureColumns(AllColumns);
                foreach (var row in table.Rows)
                {
                    if (!table.Get(row, "Site").Equals(site, StringComparison.OrdinalIgnoreCase)) continue;
                    var keys = KeysOf(table, row);
                    if (keys.Any(removeKeys.Contains)) { if (table.Get(row, RemovedColumn).Length == 0) table.Set(row, RemovedColumn, stamp); }
                    else if (keys.Any(backKeys.Contains)) table.Set(row, RemovedColumn, "");
                }
                table.WriteAtomically(_path);
            }
            foreach (var r in remove) { r.Removed = true; r.Misses = 0; }
            foreach (var r in back) r.Removed = false;
            return new PresenceChange(remove.Count, back.Count, null);
        }
    }

    /// <summary>
    /// Brings a file written by an older version up to date: converts the old raw Posted column to DaysSincePosted (as of
    /// each row's FirstSeenUtc) and adds ShortList and the AI columns. Returns a description of the change, or null.
    /// </summary>
    private static string? UpgradeColumns(CsvTable table, ILogger logger)
    {
        var changes = new List<string>();
        var posted = table.IndexOf("Posted");
        if (posted >= 0 && table.IndexOf("DaysSincePosted") < 0)
        {
            foreach (var row in table.Rows)
            {
                var seen = DateTimeOffset.TryParse(table.Get(row, "FirstSeenUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                    ? t : DateTimeOffset.UtcNow;
                row[posted] = PostedAge.DaysSince(row[posted], seen) ?? "";
            }
            table.Columns[posted] = "DaysSincePosted";
            changes.Add($"converted Posted to DaysSincePosted for {table.Rows.Count} rows");
        }
        var before = table.Columns.Count;
        if (table.EnsureColumns(AllColumns))
            changes.Add($"added columns {string.Join(", ", table.Columns.Skip(before))}");
        return changes.Count == 0 ? null : string.Join("; ", changes);
    }

    private void Backup(string reason)
    {
        var dir = Path.GetDirectoryName(_path)!;
        var name = Path.GetFileNameWithoutExtension(_path);
        var backup = Path.Combine(dir, $"{name}.before-upgrade-{DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.csv");
        File.Copy(_path, backup);
    }

    /// <summary>
    /// Dedupe keys for a row already in the file. A JobId that Excel turned into scientific notation (e.g. "1.04629E+11"
    /// after an edit-and-save) no longer matches, so such rows are also known by their URL.
    /// </summary>
    private static IEnumerable<string> KeysOf(CsvTable table, string[] row)
    {
        var job = new JobPosting
        {
            Site = table.Get(row, "Site"), Id = NullIfEmpty(table.Get(row, "JobId")), Title = table.Get(row, "Title"),
            Location = NullIfEmpty(table.Get(row, "Location")), Url = NullIfEmpty(table.Get(row, "Url")),
        };
        yield return job.DedupeKey;
        if (job.Id is null || ExcelMangledNumber().IsMatch(job.Id))
            if (UrlKey(job.Site, job.Url) is { } k) yield return k;
    }

    private static string? UrlKey(string site, string? url) =>
        string.IsNullOrWhiteSpace(url) ? null : $"{site}|url:{url.Trim()}".ToLowerInvariant();

    [GeneratedRegex(@"^\d(\.\d+)?E\+\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex ExcelMangledNumber();

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
