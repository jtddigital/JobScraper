using JobScraper.Data;
using Microsoft.Data.Sqlite;

namespace JobScraper.Companies;

/// <summary>A site's last run, as the scraper recorded it.</summary>
public sealed record SiteRun(
    DateTime? LastRunUtc, DateTime? LastOkUtc, int? Ms, int? Found, int? Listed, int? Added, bool? Complete, string? Error, DateTime? ErrorUtc, int Failures);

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
              complete = $c, failures = 0
            """, ("$now", now), ("$ms", ms), ("$f", found), ("$l", listed), ("$a", added), ("$c", complete ? 1 : 0));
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
        using var cmd = JobDb.Command(c, "SELECT site, last_run_utc, last_ok_utc, ms, found, listed, added, complete, error, error_utc, failures FROM site_status");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            runs[r.GetString(0)] = new SiteRun(JobDb.ParseStamp(JobDb.Str(r, 1)), JobDb.ParseStamp(JobDb.Str(r, 2)), JobDb.Int(r, 3), JobDb.Int(r, 4),
                JobDb.Int(r, 5), JobDb.Int(r, 6), r.IsDBNull(7) ? null : r.GetInt64(7) == 1, JobDb.Str(r, 8), JobDb.ParseStamp(JobDb.Str(r, 9)), r.GetInt32(10));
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
