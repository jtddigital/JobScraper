using System.Globalization;
using System.Text.Json.Serialization;

namespace JobScraper.Jobs;

/// <summary>
/// Which jobs: the one filter model shared by the table, the export, saved views and every automation. Text conditions take
/// alternatives separated by commas ("remote, boston" matches either; every word of one alternative must appear, see
/// <see cref="TextCriteria"/>). Empty conditions don't restrict.
/// </summary>
public sealed record JobFilter
{
    /// <summary>The search box: every word must appear in the title, company, location or department.</summary>
    public string Q { get; init; } = "";

    public string Title { get; init; } = "";
    public string TitleNot { get; init; } = "";
    public string Company { get; init; } = "";
    public string CompanyNot { get; init; } = "";
    public string Location { get; init; } = "";
    public string LocationNot { get; init; } = "";

    /// <summary>Exactly this site (template name).</summary>
    public string Site { get; init; } = "";

    /// <summary>Posted at most this many days before it was found; null for any age.</summary>
    public int? PostedWithin { get; init; }

    /// <summary>With <see cref="PostedWithin"/>: also jobs whose site gives no posting date.</summary>
    public bool IncludeUndated { get; init; }

    /// <summary>Only jobs whose site gives no posting date.</summary>
    public bool PostedUnknown { get; init; }

    /// <summary>Found by the scraper in the last so many days; null for any time.</summary>
    public int? FoundWithin { get; init; }

    /// <summary>Title match levels: High, Medium, Low, None, Unscreened. Empty for any.</summary>
    public string[] Matches { get; init; } = [];

    /// <summary>"yes": only jobs on the shortlist; "no": only jobs not on it; "": either.</summary>
    public string Starred { get; init; } = "";

    /// <summary>true: only analyzed jobs; false: only jobs not analyzed; null: either.</summary>
    public bool? Analyzed { get; init; }

    public int? MinResumeFit { get; init; }
    public int? MinContextFit { get; init; }

    /// <summary>"open": still posted; "removed": no longer posted; "": either.</summary>
    public string Posting { get; init; } = "";

    /// <summary>
    /// Your review: "none" (not marked), "applied", "rejected" (not interested), "active" (anything but not interested),
    /// or "" for any.
    /// </summary>
    public string Status { get; init; } = "";

    /// <summary>Where jobs came from: "direct" (a company's own site), "search" (a job search such as Adzuna), or "" for any.</summary>
    public string Source { get; init; } = "";

    public static readonly string[] StatusValues = ["applied", "rejected"];

    public static readonly string[] MatchLevels = ["High", "Medium", "Low", "None", "Unscreened"];

    public JobFilter Normalized() => this with
    {
        Q = (Q ?? "").Trim(), Title = Clean(Title), TitleNot = Clean(TitleNot), Company = Clean(Company), CompanyNot = Clean(CompanyNot),
        Location = Clean(Location), LocationNot = Clean(LocationNot), Site = (Site ?? "").Trim(),
        PostedWithin = PostedWithin is { } d ? Math.Clamp(d, 0, 3650) : null,
        FoundWithin = FoundWithin is { } f ? Math.Clamp(f, 0, 3650) : null,
        Matches = MatchLevels.Where(m => (Matches ?? []).Contains(m, StringComparer.OrdinalIgnoreCase)).ToArray(),
        Starred = Starred is "yes" or "no" ? Starred : "",
        MinResumeFit = MinResumeFit is { } r ? Math.Clamp(r, 0, 100) : null,
        MinContextFit = MinContextFit is { } c ? Math.Clamp(c, 0, 100) : null,
        Posting = Posting is "open" or "removed" ? Posting : "",
        Status = Status is "none" or "applied" or "rejected" or "active" ? Status : "",
        Source = Source is "direct" or "search" ? Source : "",
    };

    /// <summary>
    /// The same conditions, once normalized. (A record's own equality compares <see cref="Matches"/> by reference, so two
    /// equal filters would differ.)
    /// </summary>
    public bool SameAs(JobFilter? other) => other is not null &&
        System.Text.Json.JsonSerializer.Serialize(Normalized()) == System.Text.Json.JsonSerializer.Serialize(other.Normalized());

    /// <summary>No conditions set.</summary>
    [JsonIgnore]
    public bool IsEmpty => Normalized() is var n && n.Q.Length == 0 && n.Title.Length == 0 && n.TitleNot.Length == 0 && n.Company.Length == 0 &&
                           n.CompanyNot.Length == 0 && n.Location.Length == 0 && n.LocationNot.Length == 0 && n.Site.Length == 0 &&
                           n.PostedWithin is null && !n.PostedUnknown && n.FoundWithin is null &&
                           (n.Matches.Length == 0 || n.Matches.Length == MatchLevels.Length) && n.Starred.Length == 0 && n.Analyzed is null &&
                           n.MinResumeFit is null && n.MinContextFit is null && n.Posting.Length == 0 && n.Status.Length == 0 && n.Source.Length == 0;

    /// <summary>A short description for file names and lists, e.g. "High+Medium, title IT, still posted".</summary>
    public string Describe()
    {
        var n = Normalized();
        var parts = new List<string>();
        if (n.Matches.Length is > 0 and < 5) parts.Add(string.Join("+", n.Matches));
        if (n.Q.Length > 0) parts.Add($"\"{n.Q}\"");
        if (n.Title.Length > 0) parts.Add($"title {n.Title}");
        if (n.TitleNot.Length > 0) parts.Add($"not {n.TitleNot}");
        if (n.Company.Length > 0) parts.Add(n.Company);
        if (n.CompanyNot.Length > 0) parts.Add($"not {n.CompanyNot}");
        if (n.Location.Length > 0) parts.Add(n.Location);
        if (n.LocationNot.Length > 0) parts.Add($"not {n.LocationNot}");
        if (n.Site.Length > 0) parts.Add(n.Site);
        if (n.PostedWithin is { } p) parts.Add($"posted {p}d");
        if (n.PostedUnknown) parts.Add("no posting date");
        if (n.FoundWithin is { } f) parts.Add($"found {f}d");
        if (n.Starred == "yes") parts.Add("shortlist");
        if (n.Starred == "no") parts.Add("not shortlisted");
        if (n.Analyzed == true) parts.Add("analyzed");
        if (n.Analyzed == false) parts.Add("not analyzed");
        if (n.MinResumeFit is { } r) parts.Add($"resume {r}+");
        if (n.MinContextFit is { } c) parts.Add($"context {c}+");
        if (n.Posting == "open") parts.Add("still posted");
        if (n.Posting == "removed") parts.Add("no longer posted");
        if (n.Status == "none") parts.Add("not reviewed");
        if (n.Status == "applied") parts.Add("applied");
        if (n.Status == "rejected") parts.Add("not interested");
        if (n.Status == "active") parts.Add("not rejected");
        return parts.Count == 0 ? "all jobs" : string.Join(", ", parts);
    }

    private static string Clean(string? s) => string.Join(", ", TextCriteria.Alternatives(s));
}

/// <summary>Turns a <see cref="JobFilter"/> and a sort into SQL over the jobs table (alias-free column names).</summary>
public static class JobSql
{
    /// <summary>The company shown for a job: its Company column, or the site's name.</summary>
    public const string ShownCompany = "coalesce(nullif(company, ''), site)";

    public const string MatchRank =
        "(CASE title_match WHEN 'High' THEN 4 WHEN 'Medium' THEN 3 WHEN 'Low' THEN 2 WHEN 'None' THEN 1 ELSE 0 END)";

    /// <summary>Resume fit + context fit for analyzed jobs, -1 for the rest.</summary>
    public const string FitScore = "(CASE WHEN analyzed_utc IS NOT NULL THEN ifnull(resume_fit, 0) + ifnull(context_fit, 0) ELSE -1 END)";

    public static readonly string[] Sorts = ["star", "title", "company", "location", "posted", "found", "match", "fit", "status"];

    /// <summary>Applied first, then not reviewed, then not interested (descending).</summary>
    public const string StatusRank = "(CASE status WHEN 'applied' THEN 2 WHEN 'rejected' THEN 0 ELSE 1 END)";

    /// <summary>The natural first-click direction of each sortable column.</summary>
    public static string DefaultDir(string sort) => sort is "title" or "company" or "location" or "posted" ? "asc" : "desc";

    /// <summary>
    /// A sort in canonical form: "none" (no sorting: the newest found first), or columns with directions in priority order,
    /// "match:desc,title:asc". Accepts a single column name with <paramref name="dir"/>. Null for the default.
    /// </summary>
    public static string? NormalizeSort(string? sort, string? dir = null)
    {
        if (string.IsNullOrWhiteSpace(sort)) return null;
        if (sort.Trim() == "none") return "none";
        var parts = new List<string>();
        foreach (var piece in sort.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = piece.Split(':');
            var col = bits[0].ToLowerInvariant();
            if (!Sorts.Contains(col) || parts.Any(p => p.StartsWith(col + ":", StringComparison.Ordinal))) continue;
            var d = bits.Length > 1 ? bits[1].ToLowerInvariant() : dir;
            parts.Add($"{col}:{(d is "asc" or "desc" ? d : DefaultDir(col))}");
        }
        return parts.Count == 0 ? null : string.Join(",", parts);
    }

    /// <summary>One column's sort key (without tiebreakers), for sorting by several columns.</summary>
    private static string Primary(string col, string d) => col switch
    {
        "title" => $"title COLLATE NOCASE {d}",
        "company" => $"{ShownCompany} COLLATE NOCASE {d}",
        "location" => $"(ifnull(location, '') = ''), location COLLATE NOCASE {d}",
        "posted" => $"(posted_days IS NULL), posted_days {d}",
        "found" => $"first_seen_utc {d}",
        "fit" => $"{FitScore} {d}",
        "star" => $"shortlisted {d}",
        "status" => $"{StatusRank} {d}",
        _ => $"{MatchRank} {d}",
    };

    /// <summary>
    /// The WHERE condition for <paramref name="f"/> ("1=1" when it has none); its parameters are added to <paramref name="args"/>.
    /// </summary>
    public static string Where(JobFilter f, List<(string Name, object? Value)> args, DateTime nowUtc)
    {
        f = f.Normalized();
        var parts = new List<string>();
        string P(object? value)
        {
            var name = "$f" + args.Count.ToString(CultureInfo.InvariantCulture);
            args.Add((name, value));
            return name;
        }

        if (f.Q.Length > 0)
            parts.Add($"all_words({P(f.Q)}, title || char(1) || {ShownCompany} || char(1) || site || char(1) || ifnull(location, '') || char(1) || ifnull(department, ''))");
        if (f.Title.Length > 0 || f.TitleNot.Length > 0) parts.Add($"text_passes({P(f.Title)}, {P(f.TitleNot)}, title)");
        if (f.Company.Length > 0 || f.CompanyNot.Length > 0) parts.Add($"text_passes({P(f.Company)}, {P(f.CompanyNot)}, {ShownCompany} || ' ' || site)");
        if (f.Location.Length > 0 || f.LocationNot.Length > 0) parts.Add($"text_passes({P(f.Location)}, {P(f.LocationNot)}, ifnull(location, ''))");
        if (f.Site.Length > 0) parts.Add($"site = {P(f.Site)} COLLATE NOCASE");

        if (f.Matches.Length is > 0 and < 5)
        {
            var levels = f.Matches.Where(m => m != "Unscreened").Select(m => P(m)).ToList();
            var cond = new List<string>();
            if (levels.Count > 0) cond.Add($"title_match IN ({string.Join(", ", levels)})");
            if (f.Matches.Contains("Unscreened")) cond.Add("ifnull(title_match, '') = ''");
            parts.Add("(" + string.Join(" OR ", cond) + ")");
        }

        if (f.Starred == "yes") parts.Add("shortlisted = 1");
        if (f.Starred == "no") parts.Add("shortlisted = 0");
        if (f.Posting == "open") parts.Add("removed_utc IS NULL");
        if (f.Posting == "removed") parts.Add("removed_utc IS NOT NULL");
        if (f.Status == "none") parts.Add("ifnull(status, '') = ''");
        if (f.Status is "applied" or "rejected") parts.Add($"status = {P(f.Status)}");
        if (f.Status == "active") parts.Add("ifnull(status, '') <> 'rejected'");
        if (f.Source == "direct") parts.Add("via IS NULL");
        if (f.Source == "search") parts.Add("via IS NOT NULL");
        if (f.Analyzed == true) parts.Add("analyzed_utc IS NOT NULL");
        if (f.Analyzed == false) parts.Add("analyzed_utc IS NULL");

        // "30+" can't be said to be within any choice offered.
        if (f.PostedWithin is { } within)
        {
            var dated = $"(posted_days IS NOT NULL AND posted_at_least = 0 AND posted_days <= {P(within)})";
            parts.Add(f.IncludeUndated ? $"({dated} OR posted_days IS NULL)" : dated);
        }
        if (f.PostedUnknown) parts.Add("posted_days IS NULL");
        if (f.FoundWithin is { } found) parts.Add($"first_seen_utc >= {P(Data.JobDb.Stamp(nowUtc.AddDays(-found)))}");
        if (f.MinResumeFit is { } minResume) parts.Add($"resume_fit >= {P(minResume)}");
        if (f.MinContextFit is { } minContext) parts.Add($"context_fit >= {P(minContext)}");

        return parts.Count == 0 ? "1=1" : string.Join(" AND ", parts);
    }

    /// <summary>ORDER BY for a column of the table (each has a natural default direction), ending with a stable tiebreaker.</summary>
    public static string OrderBy(string? sort, string? dir)
    {
        var normalized = NormalizeSort(sort, dir);
        if (normalized == "none") return "id DESC"; // no sorting: the newest found first
        var keys = (normalized ?? "match:desc").Split(',').Select(p => p.Split(':')).ToList();
        if (keys.Count > 1)
            return string.Join(", ", keys.Select(k => Primary(k[0], k[1] == "desc" ? "DESC" : "ASC"))) + ", id DESC";
        sort = keys[0][0];
        dir = keys[0][1];
        var desc = (dir is "asc" or "desc" ? dir : DefaultDir(sort)) == "desc";
        var d = desc ? "DESC" : "ASC";
        return sort switch
        {
            "title" => $"title COLLATE NOCASE {d}, {ShownCompany} COLLATE NOCASE",
            "company" => $"{ShownCompany} COLLATE NOCASE {d}, title COLLATE NOCASE",
            "location" => $"(ifnull(location, '') = ''), location COLLATE NOCASE {d}, title COLLATE NOCASE",
            // Jobs with no posting date go last either way.
            "posted" => $"(posted_days IS NULL), posted_days {d}, first_seen_utc DESC",
            "found" => $"first_seen_utc {d}",
            "fit" => $"{FitScore} {d}, {MatchRank} DESC",
            "star" => $"shortlisted {d}, {MatchRank} DESC, {FitScore} DESC",
            "status" => $"{StatusRank} {d}, {MatchRank} DESC, {FitScore} DESC",
            _ => $"{MatchRank} {d}, {FitScore} DESC, (posted_days IS NULL), posted_days",
        } + ", id DESC";
    }
}

/// <summary>The jobs table's columns under their CSV names, in the CSV's order.</summary>
public static class JobColumns
{
    public static readonly (string Csv, string Sql)[] All =
    [
        ("FirstSeenUtc", "first_seen_utc"), ("Site", "site"), ("JobId", "job_id"), ("Title", "title"), ("Company", "company"),
        ("Location", "location"), ("Department", "department"), ("Url", "url"), ("DaysSincePosted", "days_since_posted"),
        ("RemovedUtc", "removed_utc"), ("ShortList", "shortlist"), ("Status", "status"), ("StatusUtc", "status_utc"),
        ("TitleMatch", "title_match"), ("TitleReason", "title_reason"),
        ("ResumeFit", "resume_fit"), ("ResumeRelevance", "resume_relevance"), ("ResumeRationale", "resume_rationale"),
        ("ContextFit", "context_fit"), ("ContextRelevance", "context_relevance"), ("ContextRationale", "context_rationale"),
        ("Summary", "summary"), ("Seniority", "seniority"), ("WorkMode", "work_mode"), ("Salary", "salary"),
        ("SalaryEstimate", "salary_estimate"),
        ("KeyRequirements", "key_requirements"), ("AnalyzedUtc", "analyzed_utc"),
        ("Description", "description"), ("DescriptionSource", "description_source"),
    ];

    public static string? SqlOf(string csv) =>
        All.FirstOrDefault(c => c.Csv.Equals(csv.Trim(), StringComparison.OrdinalIgnoreCase)).Sql;

    public static string SelectList => string.Join(", ", All.Select(c => c.Sql));
}
