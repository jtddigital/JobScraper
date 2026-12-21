using JobScraper.Data;
using Microsoft.Data.Sqlite;

namespace JobScraper.Companies;

/// <summary>A site's last run, as the scraper recorded it.</summary>
public sealed record SiteRun(
    DateTime? LastRunUtc, DateTime? LastOkUtc, int? Ms, int? Found, int? Listed, int? Added, bool? Complete, string? Error, DateTime? ErrorUtc, int Failures,
    DateTime? LastFullUtc = null, bool Acked = false);

/// <summary>One run in a site's run log.</summary>
public sealed record SiteRunEntry(long Id, DateTime StartedUtc, DateTime FinishedUtc, int? Ms, bool Ok, int? Found, int? Listed, int? Added,
    bool? Complete, string? Error);

/// <summary>A job a run added.</summary>
public sealed record SiteRunJob(string Key, string Title, string? Company, string? Location, string? Url, string? TitleMatch);

/// <summary>Each site's jobs in the database.</summary>
public sealed record SiteJobStats(long Jobs, long Open, long New24h, long New7d, long High, long Applied, long Analyzed, long Companies, DateTime? LastFoundUtc);

/// <summary>What each site's last run did (the site_status table), and its jobs.</summary>
public sealed class SiteHealth(JobDb db, ILogger<SiteHealth> logger)
{
    public void Succeeded(string site, int found, int listed, int added, bool complete, int ms)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        Write(site, """
            INSERT INTO site_status(site, last_run_utc, last_ok_utc, ms, found, listed, added, complete, failures)
            VALUES($s, $now, $now, $ms, $f, $l, $a, $c, 0)
            ON CONFLICT(site) DO UPDATE SET last_run_utc = $now, last_ok_utc = $now, ms = $ms, found = $f, listed = $l, added = $a,
              complete = $c, failures = 0, ack = 0
            """, ("$now", now), ("$ms", ms), ("$f", found), ("$l", listed), ("$a", added), ("$c", complete ? 1 : 0));
    }

    /// <summary>The site's whole listing was read (not a quick check of its first pages).</summary>
    public void MarkFull(string site) =>
        Write(site, "INSERT INTO site_status(site, last_full_utc) VALUES($s, $now) ON CONFLICT(site) DO UPDATE SET last_full_utc = $now",
            ("$now", JobDb.Stamp(DateTime.UtcNow)));

    /// <summary>The version tag saved for this listing URL, or null.</summary>
    public string? ETag(string site, string url)
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT etag, etag_url FROM site_status WHERE site = $s", null, ("$s", site));
        using var r = cmd.ExecuteReader();
        return r.Read() && !r.IsDBNull(0) && JobDb.Str(r, 1) == url ? r.GetString(0) : null;
    }

    /// <summary>Dismisses these companies' current failures (they count again once they work and fail anew).</summary>
    public int Dismiss(IEnumerable<string> sites)
    {
        using var c = db.Open();
        return sites.Sum(s => JobDb.Exec(c, "UPDATE site_status SET ack = 1 WHERE site = $s AND failures > 0", null, ("$s", s)));
    }

    public void SaveETag(string site, string url, string? etag) =>
        Write(site, "INSERT INTO site_status(site, etag, etag_url) VALUES($s, $e, $u) ON CONFLICT(site) DO UPDATE SET etag = $e, etag_url = $u",
            ("$e", etag), ("$u", etag is null ? null : url));

    /// <summary>A check the site answered "not changed": the last counts stand. Returns them (found, listed).</summary>
    public (int Found, int Listed) Unchanged(string site, int ms)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        Write(site, "UPDATE site_status SET last_run_utc = $now, last_ok_utc = $now, ms = $ms, added = 0, failures = 0 WHERE site = $s",
            ("$now", now), ("$ms", ms));
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT found, listed FROM site_status WHERE site = $s", null, ("$s", site));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (JobDb.Int(r, 0) ?? 0, JobDb.Int(r, 1) ?? 0) : (0, 0);
    }

    public DateTime? LastFull(string site)
    {
        using var c = db.Open();
        return JobDb.Scalar(c, "SELECT last_full_utc FROM site_status WHERE site = $s", null, ("$s", site)) is string s ? JobDb.ParseStamp(s) : null;
    }

    public void Failed(string site, string error, int ms)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        if (error.Length > 500) error = error[..500] + "…";
        Write(site, """
            INSERT INTO site_status(site, last_run_utc, ms, error, error_utc, failures) VALUES($s, $now, $ms, $e, $now, 1)
            ON CONFLICT(site) DO UPDATE SET last_run_utc = $now, ms = $ms, error = $e, error_utc = $now, failures = failures + 1
            """, ("$now", now), ("$ms", ms), ("$e", error));
    }

    /// <summary>Runs kept per site in the run log.</summary>
    public const int RunsKept = 60;

    /// <summary>Successful runs that keep their step log (failed runs always keep theirs).</summary>
    public const int OkLogsKept = 10;

    /// <summary>Adds a run to the site's run log and trims the oldest.</summary>
    public void Record(string site, DateTime startedUtc, DateTime finishedUtc, bool ok, int? found, int? listed, int? added, bool? complete,
        string? error, string? log)
    {
        if (log is { Length: > 64_000 }) log = log[..64_000] + "\n…";
        if (error is { Length: > 2000 }) error = error[..2000] + "…";
        Write(site, """
            INSERT INTO site_runs(site, started_utc, finished_utc, ms, ok, found, listed, added, complete, error, log)
            VALUES($s, $start, $end, $ms, $ok, $f, $l, $a, $c, $e, $log);
            DELETE FROM site_runs WHERE site = $s AND id NOT IN (SELECT id FROM site_runs WHERE site = $s ORDER BY id DESC LIMIT $keep);
            UPDATE site_runs SET log = NULL WHERE site = $s AND ok = 1 AND log IS NOT NULL
              AND id NOT IN (SELECT id FROM site_runs WHERE site = $s AND ok = 1 ORDER BY id DESC LIMIT $okLogs);
            """, ("$start", JobDb.Stamp(startedUtc)), ("$end", JobDb.Stamp(finishedUtc)), ("$ms", (int)(finishedUtc - startedUtc).TotalMilliseconds),
            ("$ok", ok ? 1 : 0), ("$f", found), ("$l", listed), ("$a", added), ("$c", complete is null ? null : complete.Value ? 1 : 0),
            ("$e", error), ("$log", log), ("$keep", RunsKept), ("$okLogs", OkLogsKept));
    }

    /// <summary>A site's run log, newest first.</summary>
    public List<SiteRunEntry> RunLog(string site, int limit = RunsKept)
    {
        var list = new List<SiteRunEntry>();
        using var c = db.Open();
        using var cmd = JobDb.Command(c, """
            SELECT id, started_utc, finished_utc, ms, ok, found, listed, added, complete, error FROM site_runs
            WHERE site = $s ORDER BY id DESC LIMIT $n
            """, null, ("$s", site), ("$n", limit));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SiteRunEntry(r.GetInt64(0), JobDb.ParseStamp(r.GetString(1)) ?? default, JobDb.ParseStamp(r.GetString(2)) ?? default,
                JobDb.Int(r, 3), r.GetInt64(4) == 1, JobDb.Int(r, 5), JobDb.Int(r, 6), JobDb.Int(r, 7), r.IsDBNull(8) ? null : r.GetInt64(8) == 1,
                JobDb.Str(r, 9)));
        return list;
    }

    /// <summary>One run: its entry, its step log (if still kept) and the jobs it added (at most <paramref name="maxJobs"/>).</summary>
    public (SiteRunEntry Run, string Site, string? Log, List<SiteRunJob> Jobs)? RunDetail(long id, int maxJobs = 500)
    {
        using var c = db.Open();
        SiteRunEntry run;
        string site;
        string? log;
        using (var cmd = JobDb.Command(c, """
            SELECT id, started_utc, finished_utc, ms, ok, found, listed, added, complete, error, site, log FROM site_runs WHERE id = $id
            """, null, ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            run = new SiteRunEntry(r.GetInt64(0), JobDb.ParseStamp(r.GetString(1)) ?? default, JobDb.ParseStamp(r.GetString(2)) ?? default,
                JobDb.Int(r, 3), r.GetInt64(4) == 1, JobDb.Int(r, 5), JobDb.Int(r, 6), JobDb.Int(r, 7), r.IsDBNull(8) ? null : r.GetInt64(8) == 1,
                JobDb.Str(r, 9));
            site = r.GetString(10);
            log = JobDb.Str(r, 11);
        }

        var jobs = new List<SiteRunJob>();
        if (run.Added is > 0)
        {
            using var cmd = JobDb.Command(c, """
                SELECT job_key, title, company, location, url, title_match FROM jobs
                WHERE site = $s AND first_seen_utc >= $start AND first_seen_utc <= $end ORDER BY title LIMIT $n
                """, null, ("$s", site), ("$start", JobDb.Stamp(run.StartedUtc)), ("$end", JobDb.Stamp(run.FinishedUtc)), ("$n", maxJobs));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                jobs.Add(new SiteRunJob(r.GetString(0), r.GetString(1), JobDb.Str(r, 2), JobDb.Str(r, 3), JobDb.Str(r, 4), JobDb.Str(r, 5)));
        }
        return (run, site, log, jobs);
    }

    private void Write(string site, string sql, params (string, object?)[] args)
    {
        try
        {
            using var c = db.Open();
            JobDb.Exec(c, sql, null, [("$s", site), .. args]);
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Couldn't record the run of {Site}: {Error}", site, ex.Message);
        }
    }

    public Dictionary<string, SiteRun> Runs()
    {
        var runs = new Dictionary<string, SiteRun>(StringComparer.OrdinalIgnoreCase);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT site, last_run_utc, last_ok_utc, ms, found, listed, added, complete, error, error_utc, failures, last_full_utc, ack FROM site_status");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            runs[r.GetString(0)] = new SiteRun(JobDb.ParseStamp(JobDb.Str(r, 1)), JobDb.ParseStamp(JobDb.Str(r, 2)), JobDb.Int(r, 3), JobDb.Int(r, 4),
                JobDb.Int(r, 5), JobDb.Int(r, 6), r.IsDBNull(7) ? null : r.GetInt64(7) == 1, JobDb.Str(r, 8), JobDb.ParseStamp(JobDb.Str(r, 9)), r.GetInt32(10),
                JobDb.ParseStamp(JobDb.Str(r, 11)), r.GetInt64(12) == 1);
        return runs;
    }

    public Dictionary<string, SiteJobStats> JobStats()
    {
        var now = DateTime.UtcNow;
        var stats = new Dictionary<string, SiteJobStats>(StringComparer.OrdinalIgnoreCase);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, """
            SELECT site, count(*), sum(removed_utc IS NULL), sum(first_seen_utc >= $d1), sum(first_seen_utc >= $d7), sum(title_match = 'High'),
                   sum(status = 'applied'), sum(analyzed_utc IS NOT NULL), count(DISTINCT company), max(first_seen_utc)
            FROM jobs GROUP BY site COLLATE NOCASE
            """, null, ("$d1", JobDb.Stamp(now.AddDays(-1))), ("$d7", JobDb.Stamp(now.AddDays(-7))));
        using var r = cmd.ExecuteReader();
        static long L(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
        while (r.Read())
            stats[r.GetString(0)] = new SiteJobStats(L(r, 1), L(r, 2), L(r, 3), L(r, 4), L(r, 5), L(r, 6), L(r, 7), L(r, 8), JobDb.ParseStamp(JobDb.Str(r, 9)));
        return stats;
    }

    public Dictionary<string, (DateTime? Next, DateTime? Last)> Schedule()
    {
        var s = new Dictionary<string, (DateTime?, DateTime?)>(StringComparer.OrdinalIgnoreCase);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT site, next_run_utc, last_run_utc FROM site_schedule");
        using var r = cmd.ExecuteReader();
        while (r.Read()) s[r.GetString(0)] = (JobDb.ParseStamp(JobDb.Str(r, 1)), JobDb.ParseStamp(JobDb.Str(r, 2)));
        return s;
    }
}
