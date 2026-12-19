using System.Text.RegularExpressions;
using JobScraper.Data;
using Microsoft.Data.Sqlite;

namespace JobScraper.Jobs;

/// <summary>
/// One listing per job across sources. A job search across job boards (an aggregator site such as Adzuna) mostly finds
/// copies of jobs the companies' own sites list. Two jobs are the same when the company and the title match (ignoring
/// case, punctuation, "&amp;"/"and" and suffixes like "Inc.") and so does the city; when either has no usable location, only
/// when the company lists that title once. A company's own copy is preferred: an aggregator's job isn't added when the job
/// is already in the list, and when a company site later lists a job an aggregator found first, the company's copy takes
/// its place, keeping your marks, shortlist, analysis and what was already notified.
/// </summary>
public sealed partial class DuplicateJobs(JobDb db, ILogger<DuplicateJobs> logger)
{
    private sealed record Row(long Id, string JobKey, string Site, string Title, string? Company, string? Location, bool Touched);

    [GeneratedRegex(@"\b(inc|incorporated|llc|l\s?l\s?c|ltd|limited|plc|corp|corporation|co|company|gmbh|ag|sa|nv|bv|holdings|group|the)\b")]
    private static partial Regex LegalWords();

    public static string CompanyKey(string? company)
    {
        var s = (company ?? "").ToLowerInvariant().Replace("&", " and ");
        s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");
        s = LegalWords().Replace(s, " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    public static string TitleKey(string title) => Regex.Replace(Regex.Replace(title.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " "), @"\s+", " ").Trim();

    /// <summary>The words of a location ("Boston, MA, US" → boston, ma, us), and its first part, the city when it has one.</summary>
    private static (HashSet<string> Words, string? City) Place(string? location)
    {
        var l = (location ?? "").ToLowerInvariant();
        var words = Regex.Split(l, @"[^\p{L}\p{N}]+").Where(w => w.Length > 1).ToHashSet();
        var parts = Regex.Split(l, @"\s*[,;|]\s*|\s+-\s+").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        // "US-MA-Boston" (iCIMS) puts the city last.
        var city = Regex.IsMatch(l, @"^[a-z]{2}-[a-z]{2}-") ? l.Split('-').Last().Trim() : parts.FirstOrDefault();
        return (words, city is { Length: > 1 } c && !Regex.IsMatch(c, "^(remote|united states|usa|us|anywhere|multiple locations?)$") ? c : null);
    }

    /// <summary>Same place: the city of one is in the other's location.</summary>
    public static bool SamePlace(string? a, string? b)
    {
        var (wa, ca) = Place(a);
        var (wb, cb) = Place(b);
        if (ca is null || cb is null) return false;
        bool In(string city, HashSet<string> words) => city.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(words.Contains);
        return In(ca, wb) || In(cb, wa);
    }

    private static bool NoPlace(string? location) => Place(location).City is null;

    /// <summary>Whether <paramref name="job"/> is a copy of one of <paramref name="rows"/> (same company and title already).</summary>
    private static Row? Match(JobPosting job, List<Row> rows)
    {
        var same = rows.FirstOrDefault(r => SamePlace(job.Location, r.Location));
        if (same is not null) return same;
        return rows.Count == 1 && (NoPlace(job.Location) || NoPlace(rows[0].Location)) ? rows[0] : null;
    }

    private List<Row> Load(SqliteConnection c, SqliteTransaction? tx, string where, params (string, object?)[] args)
    {
        using var cmd = JobDb.Command(c, $"""
            SELECT id, job_key, site, title, company, location,
                   (status IS NOT NULL OR shortlisted = 1 OR analyzed_utc IS NOT NULL OR description IS NOT NULL) AS touched
            FROM jobs WHERE {where}
            """, tx, args);
        using var r = cmd.ExecuteReader();
        var rows = new List<Row>();
        while (r.Read())
            rows.Add(new Row(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), JobDb.Str(r, 4), JobDb.Str(r, 5), r.GetInt64(6) == 1));
        return rows;
    }

    private static Dictionary<string, List<Row>> ByCompanyAndTitle(IEnumerable<Row> rows) =>
        rows.GroupBy(r => CompanyKey(r.Company) + "|" + TitleKey(r.Title)).ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>
    /// An aggregator's new jobs without the ones already in the list from another site. Returns the ones to add and how
    /// many were left out.
    /// </summary>
    public (List<JobPosting> Keep, int Skipped) WithoutListedElsewhere(string site, IReadOnlyList<JobPosting> jobs)
    {
        if (jobs.Count == 0) return ([], 0);
        // Every job in the list, the aggregator's own included: the same job can come back under another id (posted on two
        // job boards); and each kept job counts for the rest of the batch.
        using var c = db.Open();
        var index = ByCompanyAndTitle(Load(c, null, "1 = 1"));
        var keep = new List<JobPosting>();
        var skipped = 0;
        foreach (var j in jobs)
        {
            var key = CompanyKey(j.Company) + "|" + TitleKey(j.Title);
            if (index.TryGetValue(key, out var rows) && Match(j, rows) is not null) { skipped++; continue; }
            keep.Add(j);
            if (!index.TryGetValue(key, out rows)) index[key] = rows = [];
            rows.Add(new Row(0, "", site, j.Title, j.Company, j.Location, false));
        }
        return (keep, skipped);
    }

    /// <summary>
    /// A company site just added <paramref name="added"/>: aggregator copies of them give way. A copy you haven't touched is
    /// removed; one with your marks, shortlist or analysis hands them to the company's copy first. Either way, automations
    /// that already sent the aggregator's copy count the company's copy as sent. Returns how many copies were replaced.
    /// </summary>
    public int ReplaceAggregatorCopies(string site, IReadOnlyList<JobPosting> added, IReadOnlyCollection<string> aggregatorSites)
    {
        var others = aggregatorSites.Where(a => !a.Equals(site, StringComparison.OrdinalIgnoreCase)).ToList();
        if (added.Count == 0 || others.Count == 0) return 0;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var names = string.Join(",", others.Select((_, i) => "$a" + i));
        var index = ByCompanyAndTitle(Load(c, tx, $"site COLLATE NOCASE IN ({names})", [.. others.Select((a, i) => ("$a" + i, (object?)a))]));
        var replaced = 0;
        foreach (var j in added)
        {
            if (!index.TryGetValue(CompanyKey(j.Company) + "|" + TitleKey(j.Title), out var rows) || Match(j, rows) is not { } copy) continue;
            var newKey = JobFields.JobKey(j.Site, j.Id, j.Title, j.Url);
            if (copy.Touched)
                JobDb.Exec(c, $"""
                    UPDATE jobs SET {string.Join(", ", Carried.Select(col => $"{col} = coalesce({col}, (SELECT {col} FROM jobs WHERE id = $old))"))}
                    WHERE job_key = $new
                    """, tx, ("$old", copy.Id), ("$new", newKey));
            JobDb.Exec(c, """
                INSERT OR IGNORE INTO notifications_sent(automation_id, job_key, sent_utc, title, company, match)
                SELECT automation_id, $new, sent_utc, title, company, match FROM notifications_sent WHERE job_key = $old
                """, tx, ("$old", copy.JobKey), ("$new", newKey));
            JobDb.Exec(c, "UPDATE OR IGNORE analyses SET job_key = $new WHERE job_key = $old", tx, ("$old", copy.JobKey), ("$new", newKey));
            JobDb.Exec(c, "DELETE FROM jobs WHERE id = $id", tx, ("$id", copy.Id));
            rows.Remove(copy);
            replaced++;
            logger.LogInformation("{Site}: \"{Title}\" replaces {Aggregator}'s copy of it", site, j.Title, copy.Site);
        }
        if (replaced > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return replaced;
    }

    /// <summary>What the company's copy takes over from an aggregator's copy you had worked with (when it has none of its own).</summary>
    private static readonly string[] Carried =
    [
        "status", "status_utc", "shortlist", "shortlisted", "title_match", "title_reason", "resume_fit", "resume_relevance", "resume_rationale",
        "context_fit", "context_relevance", "context_rationale", "summary", "seniority", "work_mode", "salary", "key_requirements",
        "analyzed_utc", "salary_estimate", "description", "description_source", "description_utc",
    ];
}
