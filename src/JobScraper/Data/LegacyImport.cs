using System.Globalization;
using System.Text.Json;
using JobScraper.Automation;
using JobScraper.Jobs;
using JobScraper.Matching;
using Microsoft.Data.Sqlite;

namespace JobScraper.Data;

/// <summary>
/// One-time import of the files earlier versions kept, on the first start with the database: output/jobs.csv (every job,
/// including columns added by hand), output/ai/title-screen.jsonl and analysis.jsonl (the latest result per key),
/// output/settings.json (the webhook becomes automation #1, "Home Assistant") and output/notifications.jsonl (so nothing is
/// sent again). The originals are only read, never changed or deleted. Everything is imported in one transaction.
/// </summary>
public static class LegacyImport
{
    public const string DoneKey = "legacy_import_utc";

    public sealed record Counts(int Jobs, int Starred, int Analyzed, int TitleResults, int Analyses, int Automations, int Notifications);

    private static readonly JsonSerializerOptions JsonlOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>Imports from <paramref name="outputDir"/> unless an import already happened. Returns the counts, or null.</summary>
    public static Counts? RunIfNeeded(JobDb db, string outputDir, string csvPath, ILogger logger)
    {
        using var c = db.Open();
        if (JobDb.Scalar(c, "SELECT value FROM meta WHERE key = $k", null, ("$k", DoneKey)) is not null) return null;
        var hasJobs = JobDb.Count(c, "SELECT count(*) FROM jobs") > 0;
        var anything = File.Exists(csvPath) || File.Exists(Path.Combine(outputDir, "settings.json"));
        if (hasJobs || !anything)
        {
            JobDb.Exec(c, "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)", null, ("$k", DoneKey), ("$v", "none"));
            return null;
        }

        logger.LogInformation("First start with the database: importing {Dir} (the files are left as they are)", outputDir);
        var started = DateTime.UtcNow;
        using var tx = c.BeginTransaction();
        var counts = Import(c, tx, outputDir, csvPath, logger);
        JobDb.Exec(c, "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)", tx, ("$k", DoneKey), ("$v", JobDb.Stamp(DateTime.UtcNow)));
        JobDb.Exec(c, "INSERT OR REPLACE INTO meta(key, value) VALUES('legacy_import_counts', $v)", tx, ("$v", JsonSerializer.Serialize(counts, WebJson)));
        JobDb.MarkChanged(c, tx);
        tx.Commit();
        logger.LogInformation("Imported {Jobs:N0} jobs ({Starred} starred, {Analyzed} analyzed), {Titles:N0} title results, {Analyses} analyses, " +
                              "{Automations} automation(s) and {Sent} sent notifications in {Seconds:0.0} s",
            counts.Jobs, counts.Starred, counts.Analyzed, counts.TitleResults, counts.Analyses, counts.Automations, counts.Notifications,
            (DateTime.UtcNow - started).TotalSeconds);
        return counts;
    }

    private static Counts Import(SqliteConnection c, SqliteTransaction tx, string outputDir, string csvPath, ILogger logger)
    {
        var (jobs, starred, analyzed) = File.Exists(csvPath) ? ImportCsv(c, tx, csvPath) : (0, 0, 0);
        var titles = ImportTitles(c, tx, Path.Combine(outputDir, "ai", "title-screen.jsonl"));
        var analyses = ImportAnalyses(c, tx, Path.Combine(outputDir, "ai", "analysis.jsonl"));
        var (automations, automationId) = ImportSettings(c, tx, Path.Combine(outputDir, "settings.json"), logger);
        var sent = ImportNotifications(c, tx, Path.Combine(outputDir, "notifications.jsonl"), ref automationId);
        automations = (int)JobDb.Count(c, "SELECT count(*) FROM automations", tx);
        return new Counts(jobs, starred, analyzed, titles, analyses, automations, sent);
    }

    // ---------- jobs.csv ----------

    private static (int Jobs, int Starred, int Analyzed) ImportCsv(SqliteConnection c, SqliteTransaction tx, string csvPath)
    {
        var table = CsvTable.Read(csvPath);
        UpgradePostedColumn(table);

        var known = JobColumns.All.Select(x => x.Csv).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extraColumns = table.Columns.Select((name, i) => (Name: name.Trim(), Index: i)).Where(x => !known.Contains(x.Name) && x.Name.Length > 0).ToList();

        var columns = new[]
        {
            "job_key", "dedupe_key", "url_key", "weak_id", "first_seen_utc", "site", "job_id", "title", "norm_title", "company", "location",
            "department", "url", "days_since_posted", "posted_days", "posted_at_least", "removed_utc", "shortlist", "shortlisted",
            "title_match", "title_reason", "resume_fit", "resume_relevance", "resume_rationale", "context_fit", "context_relevance",
            "context_rationale", "summary", "seniority", "work_mode", "salary", "salary_estimate", "key_requirements", "analyzed_utc", "extra",
        };
        using var insert = JobDb.Command(c, $"INSERT INTO jobs({string.Join(", ", columns)}) VALUES({string.Join(", ", columns.Select(x => "$" + x))})", tx);
        foreach (var col in columns) insert.Parameters.Add(new SqliteParameter("$" + col, null));
        void Set(string col, object? value) => insert.Parameters["$" + col].Value = value switch
        {
            null => DBNull.Value,
            string s when s.Length == 0 => DBNull.Value,
            _ => value,
        };

        int jobs = 0, starred = 0, analyzed = 0;
        foreach (var row in table.Rows)
        {
            string Get(string col) => table.Get(row, col).Trim();
            var site = Get("Site");
            var title = table.Get(row, "Title");
            if (site.Length == 0 && title.Trim().Length == 0) continue; // an empty line Excel left behind
            var id = NullIfEmpty(Get("JobId"));
            var url = NullIfEmpty(Get("Url"));
            var location = NullIfEmpty(table.Get(row, "Location"));
            var posting = new JobPosting { Site = site, Id = id, Title = title, Location = location, Url = url };
            var days = Get("DaysSincePosted");
            var (pdays, atLeast) = JobFields.ParseDays(days);
            var shortlist = table.Get(row, "ShortList");
            var isStarred = JobFields.IsShortListed(shortlist);

            Set("job_key", JobFields.JobKey(site, id, title, url));
            Set("dedupe_key", posting.DedupeKey);
            Set("url_key", JobFields.UrlKey(site, url));
            Set("weak_id", JobFields.WeakId(id) ? 1 : 0);
            Set("first_seen_utc", NormalizeStamp(Get("FirstSeenUtc")) ?? JobDb.Stamp(DateTime.UtcNow));
            Set("site", site);
            Set("job_id", id);
            Set("title", title);
            Set("norm_title", JobFields.NormalizeTitle(title));
            Set("company", table.Get(row, "Company"));
            Set("location", location);
            Set("department", table.Get(row, "Department"));
            Set("url", url);
            Set("days_since_posted", days);
            Set("posted_days", pdays);
            Set("posted_at_least", atLeast ? 1 : 0);
            Set("removed_utc", NormalizeStamp(Get("RemovedUtc")) ?? NullIfEmpty(Get("RemovedUtc")));
            Set("shortlist", shortlist);
            Set("shortlisted", isStarred ? 1 : 0);
            Set("title_match", Get("TitleMatch"));
            Set("title_reason", table.Get(row, "TitleReason"));
            Set("resume_fit", Int(Get("ResumeFit")));
            Set("resume_relevance", table.Get(row, "ResumeRelevance"));
            Set("resume_rationale", table.Get(row, "ResumeRationale"));
            Set("context_fit", Int(Get("ContextFit")));
            Set("context_relevance", table.Get(row, "ContextRelevance"));
            Set("context_rationale", table.Get(row, "ContextRationale"));
            Set("summary", table.Get(row, "Summary"));
            Set("seniority", table.Get(row, "Seniority"));
            Set("work_mode", table.Get(row, "WorkMode"));
            Set("salary", table.Get(row, "Salary"));
            Set("salary_estimate", JobFields.SalaryEstimate(table.Get(row, "Salary")));
            Set("key_requirements", table.Get(row, "KeyRequirements"));
            var analyzedUtc = Get("AnalyzedUtc");
            Set("analyzed_utc", NormalizeStamp(analyzedUtc) ?? NullIfEmpty(analyzedUtc));

            // Columns added by hand (in Excel) are kept, with their values, in extra.
            var extra = extraColumns.Where(x => x.Index < row.Length && row[x.Index].Length > 0)
                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => row[g.First().Index]);
            Set("extra", extra.Count == 0 ? null : JsonSerializer.Serialize(extra));

            insert.ExecuteNonQuery();
            jobs++;
            if (isStarred) starred++;
            if (analyzedUtc.Length > 0) analyzed++;
        }
        if (extraColumns.Count > 0)
            JobDb.SetSetting(c, tx, "extra_columns", JsonSerializer.Serialize(extraColumns.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase)));
        return (jobs, starred, analyzed);
    }

    /// <summary>A CSV from a much older version has the site's raw Posted value; turn it into DaysSincePosted as of FirstSeenUtc.</summary>
    private static void UpgradePostedColumn(CsvTable table)
    {
        var posted = table.IndexOf("Posted");
        if (posted < 0 || table.IndexOf("DaysSincePosted") >= 0) return;
        foreach (var row in table.Rows)
        {
            var seen = DateTimeOffset.TryParse(table.Get(row, "FirstSeenUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                ? t : DateTimeOffset.UtcNow;
            row[posted] = PostedAge.DaysSince(row[posted], seen) ?? "";
        }
        table.Columns[posted] = "DaysSincePosted";
    }

    // ---------- AI results ----------

    private static int ImportTitles(SqliteConnection c, SqliteTransaction tx, string path)
    {
        var latest = new Dictionary<(string, string), TitleRecord>();
        foreach (var r in ReadLines<TitleRecord>(path))
            if (r.Title is not null && r.Profile is not null && r.Match is not null)
                latest[(r.Profile, JobFields.NormalizeTitle(r.Title))] = r; // later lines win, as in the old cache
        foreach (var r in latest.Values) AiResults.PutTitle(c, tx, r with { Reason = r.Reason ?? "", Model = r.Model ?? "" });
        return latest.Count;
    }

    private static int ImportAnalyses(SqliteConnection c, SqliteTransaction tx, string path)
    {
        var latest = new Dictionary<(string, string), AnalysisRecord>();
        foreach (var r in ReadLines<AnalysisRecord>(path))
            if (r.Key is not null && r.Profile is not null && r.Result is not null)
                latest[(r.Profile, r.Key)] = r;
        foreach (var r in latest.Values) AiResults.PutAnalysis(c, tx, r with { Model = r.Model ?? "", PostingSource = r.PostingSource ?? "" });
        return latest.Count;
    }

    // ---------- settings.json and notifications.jsonl ----------

    /// <summary>Automatic screening becomes a setting; the webhook becomes automation #1, "Home Assistant", keeping its sinceUtc.</summary>
    private static (int Automations, long? Id) ImportSettings(SqliteConnection c, SqliteTransaction tx, string path, ILogger logger)
    {
        if (!File.Exists(path)) return (0, null);
        AutomationSettings? s;
        try
        {
            s = JsonSerializer.Deserialize<AutomationSettings>(File.ReadAllText(path), WebJson);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning("Couldn't read {File} ({Error}); automation starts empty", path, ex.Message);
            return (0, null);
        }
        if (s is null) return (0, null);
        JobDb.SetSetting(c, tx, AutomationStore.AutoScreenKey, s.AutoScreen ? "true" : "false");
        var a = AutomationStore.FromWebhook(s.Webhook ?? new WebhookSettings()) with { Name = "Home Assistant", Position = 1 };
        var id = AutomationStore.Insert(c, tx, a);
        return (1, id);
    }

    private sealed record LegacyNotification(DateTime At, string Key, string? Title, string? Company, string? Match, bool Ok, string? Error);

    private static int ImportNotifications(SqliteConnection c, SqliteTransaction tx, string path, ref long? automationId)
    {
        var sent = ReadLines<LegacyNotification>(path, WebJson).Where(r => r is { Ok: true, Key: not null }).ToList();
        if (sent.Count == 0) return 0;
        automationId ??= AutomationStore.Insert(c, tx, new JobAutomation { Name = "Home Assistant", Position = 1 });
        var n = 0;
        foreach (var r in sent)
            n += JobDb.Exec(c, """
                INSERT OR IGNORE INTO notifications_sent(automation_id, job_key, sent_utc, title, company, match) VALUES($a, $k, $t, $title, $co, $m)
                """, tx, ("$a", automationId), ("$k", r.Key), ("$t", JobDb.Stamp(r.At)), ("$title", r.Title), ("$co", r.Company), ("$m", r.Match));
        return n;
    }

    // ---------- helpers ----------

    private static IEnumerable<T> ReadLines<T>(string path, JsonSerializerOptions? options = null)
    {
        if (!File.Exists(path)) yield break;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            T? item;
            try { item = JsonSerializer.Deserialize<T>(line, options ?? JsonlOptions); }
            catch (JsonException) { continue; } // a line cut short by a crash
            if (item is not null) yield return item;
        }
    }

    private static string? NormalizeStamp(string s) =>
        s.Length > 0 && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? JobDb.Stamp(t) : null;

    private static int? Int(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
