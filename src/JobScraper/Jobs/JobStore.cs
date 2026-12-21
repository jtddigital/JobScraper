using JobScraper.Data;
using Microsoft.Data.Sqlite;

namespace JobScraper.Jobs;

/// <summary>
/// The scraper's view of the jobs table: which jobs are already known (dedupe), recording new ones, and noticing jobs that
/// left their site. Also keeps each site's schedule, so a restart doesn't poll every site at once.
/// </summary>
/// <remarks>
/// DaysSincePosted is the job's age when it was recorded (as of FirstSeenUtc), so FirstSeenUtc minus DaysSincePosted is the
/// posting date. A value like "30+" means the site only said "30+ days ago".
/// </remarks>
public sealed class JobStore(JobDb db, ILogger<JobStore> logger)
{
    /// <summary>A job must be missing from this many complete listings in a row before it's marked removed.</summary>
    public const int MissesBeforeRemoved = 2;

    public string DatabasePath => db.FilePath;

    /// <summary>The jobs already recorded for one site, to tell which scraped jobs are new.</summary>
    public sealed class KnownJobs(HashSet<string> dedupeKeys, HashSet<string> weakUrlKeys)
    {
        public bool Contains(JobPosting job) =>
            dedupeKeys.Contains(job.DedupeKey) || (JobFields.UrlKey(job.Site, job.Url) is { } k && weakUrlKeys.Contains(k));

        public void Add(JobPosting job) => dedupeKeys.Add(job.DedupeKey);
    }

    /// <summary>
    /// The keys of a site's recorded jobs. A job is known by its site+id key; a recorded job whose id is missing or was
    /// mangled by Excel is also known by its URL.
    /// </summary>
    public KnownJobs Known(string site)
    {
        using var c = db.Open();
        return Known(c, null, site);
    }

    private static KnownJobs Known(SqliteConnection c, SqliteTransaction? tx, string site)
    {
        var dedupe = new HashSet<string>(StringComparer.Ordinal);
        var urls = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = JobDb.Command(c, "SELECT dedupe_key, url_key, weak_id FROM jobs WHERE site = $s COLLATE NOCASE", tx, ("$s", site));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            dedupe.Add(r.GetString(0));
            if (!r.IsDBNull(1) && r.GetInt64(2) == 1) urls.Add(r.GetString(1));
        }
        return new KnownJobs(dedupe, urls);
    }

    /// <summary>Records the jobs not seen before and returns them.</summary>
    /// <summary>Records new jobs; <paramref name="via"/> names the job search (aggregator) they came through.</summary>
    public IReadOnlyList<JobPosting> AddNew(string site, IEnumerable<JobPosting> jobs, string? via = null)
    {
        var now = DateTimeOffset.UtcNow;
        var stamp = JobDb.Stamp(now);
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var known = Known(c, tx, site); // checked again inside the write transaction
        var added = new List<JobPosting>();
        using var insert = JobDb.Command(c, """
            INSERT INTO jobs(job_key, dedupe_key, url_key, weak_id, first_seen_utc, site, job_id, title, norm_title, company, location,
                             department, url, days_since_posted, posted_days, posted_at_least, via)
            VALUES($key, $dedupe, $urlKey, $weak, $seen, $site, $id, $title, $norm, $company, $location, $department, $url, $days, $pdays, $atLeast, $via)
            """, tx);
        insert.Parameters.Add(new SqliteParameter("$via", (object?)via ?? DBNull.Value));
        foreach (var name in new[] { "$key", "$dedupe", "$urlKey", "$weak", "$seen", "$site", "$id", "$title", "$norm", "$company", "$location",
                     "$department", "$url", "$days", "$pdays", "$atLeast" })
            insert.Parameters.Add(new SqliteParameter(name, null));

        foreach (var j in jobs)
        {
            if (known.Contains(j)) continue;
            known.Add(j);
            var days = PostedAge.DaysSince(j.Posted, now);
            var (pdays, atLeast) = JobFields.ParseDays(days);
            object? V(string? s) => string.IsNullOrEmpty(s) ? DBNull.Value : s;
            insert.Parameters["$key"].Value = JobFields.JobKey(j.Site, j.Id, j.Title, j.Url);
            insert.Parameters["$dedupe"].Value = j.DedupeKey;
            insert.Parameters["$urlKey"].Value = V(JobFields.UrlKey(j.Site, j.Url));
            insert.Parameters["$weak"].Value = JobFields.WeakId(j.Id) ? 1 : 0;
            insert.Parameters["$seen"].Value = stamp;
            insert.Parameters["$site"].Value = j.Site;
            insert.Parameters["$id"].Value = V(j.Id);
            insert.Parameters["$title"].Value = j.Title;
            insert.Parameters["$norm"].Value = JobFields.NormalizeTitle(j.Title);
            insert.Parameters["$company"].Value = V(j.Company);
            insert.Parameters["$location"].Value = V(j.Location);
            insert.Parameters["$department"].Value = V(j.Department);
            insert.Parameters["$url"].Value = V(j.Url);
            insert.Parameters["$days"].Value = V(days);
            insert.Parameters["$pdays"].Value = pdays is { } p ? p : DBNull.Value;
            insert.Parameters["$atLeast"].Value = atLeast ? 1 : 0;
            insert.ExecuteNonQuery();
            added.Add(j);
        }
        if (added.Count > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return added;
    }

    /// <summary>What a poll changed: jobs newly marked removed, jobs back on the site, or why nothing was checked.</summary>
    public sealed record PresenceChange(int Removed, int Back, string? Skipped);

    /// <summary>
    /// Compares a site's recorded jobs with what it lists now. A job missing from <see cref="MissesBeforeRemoved"/> complete
    /// listings in a row is marked removed (RemovedUtc); a removed job that's listed again has the mark cleared. Nothing is
    /// marked when the listing may be incomplete (it stopped at its page limit, or listed nothing), and when more than half of
    /// a site's jobs vanish at once (usually a site or template problem) that has to be seen three times first.
    /// </summary>
    public PresenceChange UpdatePresence(string site, IReadOnlyList<JobPosting> listed, bool complete)
    {
        if (!complete) return new PresenceChange(0, 0, "the listing stopped at its page limit");
        if (listed.Count == 0) return new PresenceChange(0, 0, "the site listed no jobs");
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in listed)
        {
            present.Add(j.DedupeKey);
            if (JobFields.UrlKey(j.Site, j.Url) is { } k) present.Add(k);
        }

        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var rows = new List<(long Id, bool Listed, bool Removed, int Misses)>();
        using (var cmd = JobDb.Command(c, "SELECT id, dedupe_key, url_key, weak_id, removed_utc IS NOT NULL, misses FROM jobs WHERE site = $s COLLATE NOCASE",
                   tx, ("$s", site)))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var listedNow = present.Contains(r.GetString(1)) || (!r.IsDBNull(2) && r.GetInt64(3) == 1 && present.Contains(r.GetString(2)));
                rows.Add((r.GetInt64(0), listedNow, r.GetInt64(4) == 1, r.GetInt32(5)));
            }
        }
        if (rows.Count == 0) return new PresenceChange(0, 0, null);

        var active = rows.Count(r => !r.Removed);
        var missing = rows.Where(r => !r.Listed && !r.Removed).ToList();
        var back = rows.Where(r => r.Listed && r.Removed).ToList();
        var reset = rows.Where(r => r.Listed && r.Misses > 0).ToList();

        var suspicious = (int)JobDb.Count(c, "SELECT ifnull((SELECT suspicious FROM site_schedule WHERE site = $s), 0)", tx, ("$s", site));
        if (missing.Count >= 10 && missing.Count * 2 > active)
        {
            SetSuspicious(c, tx, site, ++suspicious);
            if (suspicious < 3)
            {
                Reset(c, tx, reset);
                tx.Commit();
                return new PresenceChange(0, 0,
                    $"{missing.Count:N0} of {active:N0} jobs vanished at once; waiting to see that again before marking them removed");
            }
        }
        else if (suspicious > 0) SetSuspicious(c, tx, site, 0);

        var stamp = JobDb.Stamp(DateTime.UtcNow);
        var removed = 0;
        using (var miss = JobDb.Command(c, "UPDATE jobs SET misses = $m, removed_utc = CASE WHEN $remove THEN $stamp ELSE removed_utc END WHERE id = $id", tx))
        {
            miss.Parameters.Add(new SqliteParameter("$m", 0));
            miss.Parameters.Add(new SqliteParameter("$remove", false));
            miss.Parameters.AddWithValue("$stamp", stamp);
            miss.Parameters.Add(new SqliteParameter("$id", 0L));
            foreach (var r in missing)
            {
                var misses = r.Misses + 1;
                var remove = misses >= MissesBeforeRemoved;
                if (remove) removed++;
                miss.Parameters["$m"].Value = remove ? 0 : misses;
                miss.Parameters["$remove"].Value = remove;
                miss.Parameters["$id"].Value = r.Id;
                miss.ExecuteNonQuery();
            }
        }
        foreach (var r in back) JobDb.Exec(c, "UPDATE jobs SET removed_utc = NULL, misses = 0 WHERE id = $id", tx, ("$id", r.Id));
        Reset(c, tx, reset);
        if (removed > 0 || back.Count > 0) JobDb.MarkChanged(c, tx);
        tx.Commit();
        return new PresenceChange(removed, back.Count, null);
    }

    private static void Reset(SqliteConnection c, SqliteTransaction tx, IEnumerable<(long Id, bool Listed, bool Removed, int Misses)> rows)
    {
        foreach (var r in rows) JobDb.Exec(c, "UPDATE jobs SET misses = 0 WHERE id = $id", tx, ("$id", r.Id));
    }

    private static void SetSuspicious(SqliteConnection c, SqliteTransaction tx, string site, int times) =>
        JobDb.Exec(c, """
            INSERT INTO site_schedule(site, suspicious) VALUES($s, $n)
            ON CONFLICT(site) DO UPDATE SET suspicious = excluded.suspicious
            """, tx, ("$s", site), ("$n", times));

    // ---------- schedule ----------

    /// <summary>When each site is next due, as saved by the last run.</summary>
    public Dictionary<string, DateTime> LoadSchedule()
    {
        var due = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT site, next_run_utc FROM site_schedule WHERE next_run_utc IS NOT NULL");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (JobDb.ParseStamp(r.GetString(1)) is { } t) due[r.GetString(0)] = t;
        return due;
    }

    public void SaveSchedule(string site, DateTime nextUtc, DateTime? lastRunUtc)
    {
        try
        {
            using var c = db.Open();
            JobDb.Exec(c, """
                INSERT INTO site_schedule(site, next_run_utc, last_run_utc) VALUES($s, $n, $l)
                ON CONFLICT(site) DO UPDATE SET next_run_utc = excluded.next_run_utc, last_run_utc = coalesce(excluded.last_run_utc, last_run_utc)
                """, null, ("$s", site), ("$n", JobDb.Stamp(nextUtc)), ("$l", lastRunUtc is { } l ? JobDb.Stamp(l) : null));
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Couldn't save the schedule for {Site}: {Error}", site, ex.Message);
        }
    }
}
