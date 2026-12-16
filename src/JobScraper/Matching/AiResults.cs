using System.Globalization;
using System.Text.Json;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Matching;

public sealed record TitleRecord(string Title, string Profile, string Model, string Match, string Reason, DateTimeOffset At);

public sealed record AnalysisRecord(string Key, string Profile, string Model, PostingAnalysis Result, string PostingSource,
    string? PostingProblem, DateTimeOffset At);

/// <summary>
/// Every AI result, in the database (tables title_results and analyses). Results are keyed by the profile hash (resume +
/// context), so nothing is paid for twice, a crash loses nothing, and going back to an earlier resume reuses its results.
/// <see cref="Apply"/> copies the current profile's results into the jobs table's AI columns.
/// </summary>
public sealed class AiResults(JobDb db)
{
    /// <summary>How analyses are stored (the same shape as the old analysis.jsonl's "result").</summary>
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public TitleRecord? GetTitle(string profile, string title)
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT title, model, match, reason, at_utc FROM title_results WHERE profile = $p AND norm_title = $t", null,
            ("$p", profile), ("$t", JobFields.NormalizeTitle(title)));
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new TitleRecord(r.GetString(0), profile, JobDb.Str(r, 1) ?? "", r.GetString(2), JobDb.Str(r, 3) ?? "", At(r.GetString(4)))
            : null;
    }

    public AnalysisRecord? GetAnalysis(string profile, string jobKey)
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT model, result, posting_source, posting_problem, at_utc FROM analyses WHERE profile = $p AND job_key = $k",
            null, ("$p", profile), ("$k", jobKey));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var result = JsonSerializer.Deserialize<PostingAnalysis>(r.GetString(1), Json)!;
        return new AnalysisRecord(jobKey, profile, JobDb.Str(r, 0) ?? "", result, JobDb.Str(r, 2) ?? "", JobDb.Str(r, 3), At(r.GetString(4)));
    }

    /// <summary>Saves title results (one transaction for the batch).</summary>
    public void Put(IReadOnlyCollection<TitleRecord> records)
    {
        if (records.Count == 0) return;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var r in records) PutTitle(c, tx, r);
        tx.Commit();
    }

    public static void PutTitle(SqliteConnection c, SqliteTransaction? tx, TitleRecord r) =>
        JobDb.Exec(c, """
            INSERT INTO title_results(profile, norm_title, title, model, match, reason, at_utc) VALUES($p, $n, $t, $m, $match, $reason, $at)
            ON CONFLICT(profile, norm_title) DO UPDATE SET title = excluded.title, model = excluded.model, match = excluded.match,
              reason = excluded.reason, at_utc = excluded.at_utc
            """, tx, ("$p", r.Profile), ("$n", JobFields.NormalizeTitle(r.Title)), ("$t", r.Title), ("$m", r.Model), ("$match", r.Match),
            ("$reason", r.Reason), ("$at", JobDb.Stamp(r.At)));

    public void Put(AnalysisRecord r)
    {
        using var c = db.Open();
        PutAnalysis(c, null, r);
    }

    public static void PutAnalysis(SqliteConnection c, SqliteTransaction? tx, AnalysisRecord r) =>
        JobDb.Exec(c, """
            INSERT INTO analyses(profile, job_key, model, result, posting_source, posting_problem, at_utc) VALUES($p, $k, $m, $r, $s, $prob, $at)
            ON CONFLICT(profile, job_key) DO UPDATE SET model = excluded.model, result = excluded.result, posting_source = excluded.posting_source,
              posting_problem = excluded.posting_problem, at_utc = excluded.at_utc
            """, tx, ("$p", r.Profile), ("$k", r.Key), ("$m", r.Model), ("$r", JsonSerializer.Serialize(r.Result, Json)), ("$s", r.PostingSource),
            ("$prob", r.PostingProblem), ("$at", JobDb.Stamp(r.At)));

    /// <summary>The job description saved for a job (Markdown), with where it came from and when.</summary>
    public (string Markdown, string Source, string? SavedUtc)? GetDescription(string jobKey)
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT description, description_source, description_utc FROM jobs WHERE job_key = $k AND description IS NOT NULL ORDER BY id LIMIT 1",
            null, ("$k", jobKey));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), JobDb.Str(r, 1) ?? "", JobDb.Str(r, 2)) : null;
    }

    /// <summary>Keeps a job's description (Markdown), so later analyses don't have to read the site again.</summary>
    public void SaveDescription(string jobKey, string markdown, string source)
    {
        using var c = db.Open();
        JobDb.Exec(c, "UPDATE jobs SET description = $d, description_source = $s, description_utc = $t WHERE job_key = $k", null,
            ("$d", markdown), ("$s", source), ("$t", JobDb.Stamp(DateTime.UtcNow)), ("$k", jobKey));
    }

    /// <summary>
    /// Writes every result of <paramref name="profile"/> into the jobs' AI columns. Jobs with results only from an earlier
    /// profile keep those until they're redone. Returns how many jobs changed.
    /// </summary>
    public int Apply(string profile)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var changed = JobDb.Exec(c, """
            UPDATE jobs SET title_match = t.match, title_reason = t.reason
            FROM title_results t
            WHERE t.profile = $p AND t.norm_title = jobs.norm_title
              AND (jobs.title_match IS NOT t.match OR jobs.title_reason IS NOT t.reason)
            """, tx, ("$p", profile));

        var pending = new List<(long Id, string Result, string At)>();
        using (var cmd = JobDb.Command(c, """
                   SELECT j.id, a.result, a.at_utc FROM jobs j JOIN analyses a ON a.profile = $p AND a.job_key = j.job_key
                   WHERE j.analyzed_utc IS NOT a.at_utc
                   """, tx, ("$p", profile)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) pending.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));

        foreach (var (id, json, at) in pending)
        {
            var a = JsonSerializer.Deserialize<PostingAnalysis>(json, Json)!;
            JobDb.Exec(c, """
                UPDATE jobs SET resume_fit = $rf, resume_relevance = $rr, resume_rationale = $rra, context_fit = $cf, context_relevance = $cr,
                  context_rationale = $cra, summary = $sum, seniority = $sen, work_mode = $wm, salary = $sal, salary_estimate = $se,
                  key_requirements = $kr, analyzed_utc = $at
                WHERE id = $id
                """, tx, ("$rf", a.Resume.Fit), ("$rr", a.Resume.Relevance), ("$rra", a.Resume.Rationale), ("$cf", a.Context?.Fit),
                ("$cr", a.Context?.Relevance), ("$cra", a.Context?.Rationale), ("$sum", a.Summary), ("$sen", a.Seniority), ("$wm", a.WorkMode),
                ("$sal", a.Salary), ("$se", a.SalaryEstimate is > 0 ? a.SalaryEstimate : JobFields.SalaryEstimate(a.Salary)), ("$kr", string.Join("; ", a.KeyRequirements ?? [])), ("$at", at), ("$id", id));
        }
        changed += pending.Count;
        if (changed > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return changed;
    }

    private static DateTimeOffset At(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.MinValue;
}
