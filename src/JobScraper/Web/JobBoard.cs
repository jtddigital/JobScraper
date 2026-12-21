using System.Text.Json;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Web;

/// <summary>One job as the web UI lists it.</summary>
public sealed record JobRow(
    string Key, string Site, string Title, string Company, string Location, string Department, string Url, string FirstSeenUtc,
    int? Days, bool DaysAtLeast, bool ShortListed, string TitleMatch, string TitleReason, int? ResumeFit, int? ContextFit,
    string ResumeRelevance, bool Analyzed, string RemovedUtc, string Status, string Via = "");

/// <summary>
/// Query-string filters for <c>GET /api/jobs</c>. <c>Q</c> searches every text column (all words must appear).
/// <c>Title</c>, <c>Company</c> and <c>Location</c> keep jobs whose column has any of their comma-separated alternatives,
/// and <c>TitleNot</c>, <c>CompanyNot</c> and <c>LocationNot</c> drop jobs that have any of theirs (see <see cref="TextCriteria"/>).
/// <c>Sort</c> is a column (title, company, location, posted, found, match, fit, star) and <c>Dir</c> is asc or desc (each
/// column has a natural default).
/// </summary>
public sealed record JobQuery(
    string? Q, string? Site, string? Title, string? Company, string? Location, string? Match, bool? Shortlisted, bool? Analyzed,
    int? PostedWithin, bool? PostedUnknown, int? SeenWithin, int? MinResumeFit, int? MinContextFit, string? Sort, string? Dir,
    int? Page, int? PageSize, string? Posting = null, string? TitleNot = null, string? CompanyNot = null, string? LocationNot = null,
    string? Filter = null)
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>The filter: <c>Filter</c> (a <see cref="JobFilter"/> as JSON) when given, otherwise the separate parameters.</summary>
    public JobFilter ToFilter() => Filter is { Length: > 0 } json
        ? System.Text.Json.JsonSerializer.Deserialize<JobFilter>(json, Json) ?? new JobFilter()
        : FromParameters();

    private JobFilter FromParameters() => new()
    {
        Q = Q ?? "", Site = Site ?? "", Title = Title ?? "", TitleNot = TitleNot ?? "", Company = Company ?? "", CompanyNot = CompanyNot ?? "",
        Location = Location ?? "", LocationNot = LocationNot ?? "",
        Matches = (Match ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        Starred = Shortlisted switch { true => "yes", false => "no", _ => "" }, Posting = Posting ?? "", Analyzed = Analyzed,
        PostedWithin = PostedWithin, PostedUnknown = PostedUnknown == true, FoundWithin = SeenWithin, MinResumeFit = MinResumeFit,
        MinContextFit = MinContextFit,
    };
}

/// <summary>The jobs table as the web UI sees it: filtered, sorted and paged by SQL. Shortlist edits are saved straight in.</summary>
public sealed class JobBoard(JobDb db)
{
    private const string RowColumns =
        $"job_key, site, title, {JobSql.ShownCompany}, ifnull(location, ''), ifnull(department, ''), ifnull(url, ''), first_seen_utc, " +
        "posted_days, posted_at_least, shortlisted, ifnull(title_match, ''), ifnull(title_reason, ''), resume_fit, context_fit, " +
        "ifnull(resume_relevance, ''), analyzed_utc IS NOT NULL, ifnull(removed_utc, ''), ifnull(status, ''), ifnull(via, '')";

    public (long Total, List<JobRow> Items) Query(JobQuery q) => Query(q.ToFilter(), q.Sort, q.Dir, q.Page, q.PageSize);

    public (long Total, List<JobRow> Items) Query(JobFilter filter, string? sort, string? dir, int? page, int? pageSize)
    {
        var args = new List<(string, object?)>();
        var where = JobSql.Where(filter, args, DateTime.UtcNow);
        var size = Math.Clamp(pageSize ?? 50, 1, 500);
        var p = Math.Max(1, page ?? 1);
        using var c = db.Open();
        var total = JobDb.Count(c, $"SELECT count(*) FROM jobs WHERE {where}", null, [.. args]);
        using var cmd = JobDb.Command(c, $"SELECT {RowColumns} FROM jobs WHERE {where} ORDER BY {JobSql.OrderBy(sort, dir)} LIMIT $limit OFFSET $offset",
            null, [.. args, ("$limit", size), ("$offset", (long)(p - 1) * size)]);
        using var r = cmd.ExecuteReader();
        var items = new List<JobRow>(size);
        while (r.Read())
            items.Add(new JobRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), JobDb.Int(r, 8), r.GetInt64(9) == 1, r.GetInt64(10) == 1, r.GetString(11), r.GetString(12), JobDb.Int(r, 13),
                JobDb.Int(r, 14), r.GetString(15), r.GetInt64(16) == 1, r.GetString(17), r.GetString(18), r.GetString(19)));
        return (total, items);
    }

    /// <summary>Every column of one job, by its CSV name (columns added in Excel included).</summary>
    public Dictionary<string, string>? Detail(string key)
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, $"SELECT {JobColumns.SelectList}, extra FROM jobs WHERE job_key = $k ORDER BY id LIMIT 1", null, ("$k", key));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var detail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < JobColumns.All.Length; i++)
            detail[JobColumns.All[i].Csv] = r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (JobDb.Str(r, JobColumns.All.Length) is { } extra)
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(extra) ?? [])
                detail.TryAdd(k, v);
        detail["Key"] = key;
        return detail;
    }

    /// <summary>Puts jobs on (or takes them off) the shortlist.</summary>
    public int SetShortList(IReadOnlyCollection<string> keys, bool on)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var changed = JobDb.Exec(c, """
            UPDATE jobs SET shortlist = $v, shortlisted = $on
            WHERE job_key IN (SELECT value FROM json_each($keys)) AND shortlisted <> $on
            """, tx, ("$v", on ? "x" : null), ("$on", on ? 1 : 0), ("$keys", JsonSerializer.Serialize(keys)));
        if (changed > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return changed;
    }

    /// <summary>Marks jobs as applied or not interested ("rejected"), or clears the mark ("").</summary>
    public int SetStatus(IReadOnlyCollection<string> keys, string status)
    {
        if (status.Length > 0 && !JobFilter.StatusValues.Contains(status)) throw new ArgumentException("Unknown status.");
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var changed = JobDb.Exec(c, """
            UPDATE jobs SET status = $s, status_utc = $t
            WHERE job_key IN (SELECT value FROM json_each($keys)) AND ifnull(status, '') <> ifnull($s, '')
            """, tx, ("$s", status.Length == 0 ? null : status), ("$t", status.Length == 0 ? null : JobDb.Stamp(DateTime.UtcNow)),
            ("$keys", JsonSerializer.Serialize(keys)));
        if (changed > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return changed;
    }

    public object Stats()
    {
        using var c = db.Open();
        var since = JobDb.Stamp(DateTime.UtcNow.AddDays(-1));
        using var cmd = JobDb.Command(c, """
            SELECT count(*), sum(first_seen_utc >= $since), sum(shortlisted), sum(analyzed_utc IS NOT NULL), sum(removed_utc IS NOT NULL),
                   count(DISTINCT site COLLATE NOCASE), max(first_seen_utc), sum(status = 'applied'), sum(status = 'rejected')
            FROM jobs
            """, null, ("$since", since));
        using var r = cmd.ExecuteReader();
        r.Read();
        long L(int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
        var stats = new { total = L(0), newLastDay = L(1), shortlisted = L(2), analyzed = L(3), removed = L(4), companies = L(5), updatedUtc = JobDb.Str(r, 6),
            applied = L(7), rejected = L(8) };

        var matches = new Dictionary<string, long>();
        using (var m = JobDb.Command(c, "SELECT ifnull(nullif(title_match, ''), 'Unscreened'), count(*) FROM jobs GROUP BY 1"))
        using (var mr = m.ExecuteReader())
            while (mr.Read()) matches[mr.GetString(0)] = mr.GetInt64(1);
        return new
        {
            stats.total, stats.newLastDay, stats.shortlisted, stats.analyzed, stats.removed, stats.companies, matches, stats.updatedUtc,
            stats.applied, stats.rejected,
        };
    }

    public IEnumerable<object> Sites()
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, """
            SELECT site, count(*), sum(title_match = 'High') FROM jobs GROUP BY site COLLATE NOCASE ORDER BY site COLLATE NOCASE
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<object>();
        while (r.Read()) list.Add(new { site = r.GetString(0), jobs = r.GetInt64(1), high = r.IsDBNull(2) ? 0 : r.GetInt64(2) });
        return list;
    }

    /// <summary>The database stayed locked by another writer for too long.</summary>
    public static bool IsBusy(Exception ex) => ex is SqliteException { SqliteErrorCode: 5 or 6 };
}
