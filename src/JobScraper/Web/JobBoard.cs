using System.Globalization;
using JobScraper.Jobs;
using JobScraper.Matching;
using Microsoft.Extensions.Options;

namespace JobScraper.Web;

/// <summary>One job as the web UI lists it.</summary>
public sealed record JobRow(
    string Key, string Site, string Title, string Company, string Location, string Department, string Url, string FirstSeenUtc,
    int? Days, bool DaysAtLeast, bool ShortListed, string TitleMatch, string TitleReason, int? ResumeFit, int? ContextFit,
    string ResumeRelevance, bool Analyzed, string RemovedUtc);

/// <summary>
/// Query-string filters for <c>GET /api/jobs</c>. <c>Q</c> searches every text column (all words must appear).
/// <c>Title</c>, <c>Company</c> and <c>Location</c> keep jobs whose column has any of their comma-separated alternatives,
/// and <c>TitleNot</c>, <c>CompanyNot</c> and <c>LocationNot</c> drop jobs that have any of theirs (see <see cref="TextCriteria"/>). <c>Sort</c> is a column (title, company, location, posted,
/// found, match, fit, star) and <c>Dir</c> is asc or desc (each column has a natural default).
/// </summary>
public sealed record JobQuery(
    string? Q, string? Site, string? Title, string? Company, string? Location, string? Match, bool? Shortlisted, bool? Analyzed,
    int? PostedWithin, bool? PostedUnknown, int? SeenWithin, int? MinResumeFit, int? MinContextFit, string? Sort, string? Dir,
    int? Page, int? PageSize, string? Posting = null, string? TitleNot = null, string? CompanyNot = null, string? LocationNot = null);

/// <summary>
/// The jobs CSV as the web UI sees it: re-read only when the file changes (the scraper appends while it runs), filtered,
/// sorted and paged in memory. Shortlist edits are written back under the same lock the scraper and AI runs use.
/// </summary>
public sealed class JobBoard(IOptions<ScraperOptions> options, IHostEnvironment env)
{
    private sealed record Snapshot(DateTime Stamp, CsvTable Table, List<JobRow> Rows, Dictionary<string, int> RowIndex);

    private static readonly Dictionary<string, int> MatchRank = new(StringComparer.OrdinalIgnoreCase)
        { ["High"] = 4, ["Medium"] = 3, ["Low"] = 2, ["None"] = 1 };

    private readonly Lock _lock = new();
    private Snapshot? _snapshot;

    public string CsvPath { get; } = Path.GetFullPath(Path.IsPathRooted(options.Value.OutputCsv)
        ? options.Value.OutputCsv : Path.Combine(env.ContentRootPath, options.Value.OutputCsv));

    private Snapshot Current()
    {
        lock (_lock)
        {
            if (!File.Exists(CsvPath)) return _snapshot = new Snapshot(default, new CsvTable(CsvJobStore.AllColumns), [], []);
            var stamp = File.GetLastWriteTimeUtc(CsvPath);
            if (_snapshot is { } s && s.Stamp == stamp) return s;

            var table = CsvTable.Read(CsvPath);
            var rows = new List<JobRow>(table.Rows.Count);
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < table.Rows.Count; i++)
            {
                var r = table.Rows[i];
                var key = AiJob.FromRow(table, r).Key;
                index.TryAdd(key, i);
                var days = table.Get(r, "DaysSincePosted");
                rows.Add(new JobRow(
                    key, table.Get(r, "Site"), table.Get(r, "Title"), Or(table.Get(r, "Company"), table.Get(r, "Site")), table.Get(r, "Location"),
                    table.Get(r, "Department"), table.Get(r, "Url"), table.Get(r, "FirstSeenUtc"),
                    int.TryParse(days.TrimEnd('+'), out var d) ? d : null, days.EndsWith('+'),
                    AiRunner.IsShortListed(table.Get(r, CsvJobStore.ShortListColumn)), table.Get(r, "TitleMatch"), table.Get(r, "TitleReason"),
                    Int(table.Get(r, "ResumeFit")), Int(table.Get(r, "ContextFit")), table.Get(r, "ResumeRelevance"),
                    table.Get(r, "AnalyzedUtc").Length > 0, table.Get(r, CsvJobStore.RemovedColumn)));
            }
            return _snapshot = new Snapshot(stamp, table, rows, index);
        }
    }

    public (int Total, List<JobRow> Items) Query(JobQuery q)
    {
        IEnumerable<JobRow> rows = Current().Rows;

        if (q.Q is { Length: > 0 } text)
            rows = rows.Where(r => AllWords(text, r.Title, r.Company, r.Site, r.Location, r.Department));
        if (q.Title is { Length: > 0 } || q.TitleNot is { Length: > 0 })
            rows = rows.Where(r => TextCriteria.Passes(q.Title, q.TitleNot, r.Title));
        if (q.Company is { Length: > 0 } || q.CompanyNot is { Length: > 0 })
            rows = rows.Where(r => TextCriteria.Passes(q.Company, q.CompanyNot, $"{r.Company} {r.Site}"));
        if (q.Location is { Length: > 0 } || q.LocationNot is { Length: > 0 })
            rows = rows.Where(r => TextCriteria.Passes(q.Location, q.LocationNot, r.Location));
        if (q.Site is { Length: > 0 } site) rows = rows.Where(r => r.Site.Equals(site, StringComparison.OrdinalIgnoreCase));
        if (q.Match is { Length: > 0 } match)
        {
            var wanted = match.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(m => m.Equals("Unscreened", StringComparison.OrdinalIgnoreCase) ? "" : m).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(r => wanted.Contains(r.TitleMatch));
        }
        if (q.Shortlisted is { } starred) rows = rows.Where(r => r.ShortListed == starred);
        if (q.Posting == "open") rows = rows.Where(r => r.RemovedUtc.Length == 0);
        if (q.Posting == "removed") rows = rows.Where(r => r.RemovedUtc.Length > 0);
        if (q.Analyzed is { } analyzed) rows = rows.Where(r => r.Analyzed == analyzed);
        if (q.PostedWithin is { } posted) rows = rows.Where(r => r.Days is { } d && !r.DaysAtLeast && d <= posted); // "30+" can't be said to be within
        if (q.PostedUnknown == true) rows = rows.Where(r => r.Days is null);
        if (q.MinResumeFit is { } minResume) rows = rows.Where(r => r.ResumeFit >= minResume);
        if (q.MinContextFit is { } minContext) rows = rows.Where(r => r.ContextFit >= minContext);
        if (q.SeenWithin is { } seenDays)
        {
            var since = DateTime.UtcNow.AddDays(-seenDays).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            rows = rows.Where(r => string.CompareOrdinal(r.FirstSeenUtc, since) >= 0);
        }

        rows = Sort(rows, q.Sort ?? "match", q.Dir);

        var list = rows as IList<JobRow> ?? rows.ToList();
        var size = Math.Clamp(q.PageSize ?? 50, 1, 500);
        var page = Math.Max(1, q.Page ?? 1);
        return (list.Count, list.Skip((page - 1) * size).Take(size).ToList());
    }

    /// <summary>The natural first-click direction of each sortable column.</summary>
    public static string DefaultDir(string sort) => sort is "title" or "company" or "location" or "posted" ? "asc" : "desc";

    private static IEnumerable<JobRow> Sort(IEnumerable<JobRow> rows, string sort, string? dir)
    {
        var desc = (dir ?? DefaultDir(sort)) == "desc";
        var text = StringComparer.OrdinalIgnoreCase;
        static int Fit(JobRow r) => r.Analyzed ? (r.ResumeFit ?? 0) + (r.ContextFit ?? 0) : -1;

        IOrderedEnumerable<JobRow> By<TKey>(IEnumerable<JobRow> source, Func<JobRow, TKey> key, IComparer<TKey>? cmp = null) =>
            desc ? source.OrderByDescending(key, cmp) : source.OrderBy(key, cmp);

        return sort switch
        {
            "title" => By(rows, r => r.Title, text).ThenBy(r => r.Company, text),
            "company" => By(rows, r => r.Company, text).ThenBy(r => r.Title, text),
            "location" => By(rows.OrderBy(r => r.Location.Length == 0 ? 1 : 0), r => r.Location, text).ThenBy(r => r.Title, text),
            // Jobs with no posting date go last either way.
            "posted" => rows.OrderBy(r => r.Days is null ? 1 : 0).ThenBy(r => desc ? -(r.Days ?? 0) : r.Days ?? 0)
                .ThenByDescending(r => r.FirstSeenUtc, StringComparer.Ordinal),
            "found" or "seen" => By(rows, r => r.FirstSeenUtc, StringComparer.Ordinal),
            "fit" => By(rows, Fit).ThenByDescending(r => MatchRank.GetValueOrDefault(r.TitleMatch)),
            "star" => By(rows, r => r.ShortListed).ThenByDescending(r => MatchRank.GetValueOrDefault(r.TitleMatch)).ThenByDescending(Fit),
            _ => By(rows, r => MatchRank.GetValueOrDefault(r.TitleMatch)).ThenByDescending(Fit)
                .ThenBy(r => r.Days is null ? 1 : 0).ThenBy(r => r.Days),
        };
    }

    // Every word of the filter must appear in one of the fields.
    private static bool AllWords(string filter, params string[] fields) =>
        filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(word => fields.Any(f => f.Contains(word, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Every column of one job, by name.</summary>
    public Dictionary<string, string>? Detail(string key)
    {
        var s = Current();
        if (!s.RowIndex.TryGetValue(key, out var i)) return null;
        var row = s.Table.Rows[i];
        var detail = s.Table.Columns.Select((c, j) => (c, j)).ToDictionary(x => x.c, x => row[x.j], StringComparer.OrdinalIgnoreCase);
        detail["Key"] = key;
        return detail;
    }

    /// <summary>Puts jobs on (or takes them off) the short list in the CSV. Throws IOException if the file stays locked (Excel).</summary>
    public int SetShortList(IReadOnlyCollection<string> keys, bool on)
    {
        var wanted = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        var changed = 0;
        using (CsvLock.Acquire(CsvPath))
        {
            var table = CsvTable.Read(CsvPath);
            table.EnsureColumns(CsvJobStore.AllColumns);
            foreach (var row in table.Rows)
            {
                if (!wanted.Contains(AiJob.FromRow(table, row).Key)) continue;
                var value = on ? "x" : "";
                if (AiRunner.IsShortListed(table.Get(row, CsvJobStore.ShortListColumn)) == on) continue;
                table.Set(row, CsvJobStore.ShortListColumn, value);
                changed++;
            }
            if (changed > 0) table.WriteAtomically(CsvPath);
        }
        lock (_lock) _snapshot = null;
        return changed;
    }

    public object Stats()
    {
        var s = Current();
        var since = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var matches = s.Rows.GroupBy(r => r.TitleMatch.Length == 0 ? "Unscreened" : r.TitleMatch).ToDictionary(g => g.Key, g => g.Count());
        return new
        {
            total = s.Rows.Count,
            newLastDay = s.Rows.Count(r => string.CompareOrdinal(r.FirstSeenUtc, since) >= 0),
            shortlisted = s.Rows.Count(r => r.ShortListed),
            analyzed = s.Rows.Count(r => r.Analyzed),
            removed = s.Rows.Count(r => r.RemovedUtc.Length > 0),
            companies = s.Rows.Select(r => r.Site).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            matches,
            updatedUtc = s.Stamp == default ? (DateTime?)null : s.Stamp,
        };
    }

    public IEnumerable<object> Sites() =>
        Current().Rows.GroupBy(r => r.Site, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { site = g.Key, jobs = g.Count(), high = g.Count(r => r.TitleMatch == "High") });

    private static int? Int(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string Or(string a, string b) => a.Length > 0 ? a : b;
}
