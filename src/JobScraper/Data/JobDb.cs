using System.Globalization;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Data;

/// <summary>
/// The SQLite database (output/jobscraper.db) that holds every job, AI result, automation, sent notification, saved view
/// and the scraper's schedule. WAL mode lets the web UI read while the scraper writes, and lets the command-line tools use
/// the same file while the service runs. The page cache is kept small (about 4 MB) to keep memory low.
/// </summary>
/// <remarks>
/// The text filters (<see cref="TextCriteria"/>) are registered as SQL functions on every connection, so the table, the
/// export and the automations match text exactly the same way.
/// </remarks>
public sealed class JobDb
{
    public const int SchemaVersion = 1;

    /// <summary>Page cache per connection, in KiB (negative cache_size = KiB).</summary>
    private const int CacheKib = 4096;

    private readonly string _connectionString;

    public JobDb(string path)
    {
        FilePath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, Pooling = true,
            DefaultTimeout = 30,
        }.ToString();

        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Migrate(c);
    }

    public string FilePath { get; }

    /// <summary>An open connection with the pragmas and SQL functions set. Dispose it when done (it goes back to the pool).</summary>
    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, $"PRAGMA busy_timeout=15000; PRAGMA cache_size=-{CacheKib}; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; " +
                "PRAGMA temp_store=FILE; PRAGMA mmap_size=0;");
        RegisterFunctions(c);
        return c;
    }

    /// <summary>
    /// The SQL functions every query may use:
    /// <c>text_passes(include, exclude, value)</c> and <c>text_any(filter, value)</c> (<see cref="TextCriteria"/>),
    /// <c>all_words(filter, value)</c> (search box: every word must appear), <c>is_shortlisted(value)</c> and
    /// <c>norm_title(title)</c>.
    /// </summary>
    public static void RegisterFunctions(SqliteConnection c)
    {
        c.CreateFunction("text_passes", (string? include, string? exclude, string? value) => TextCriteria.Passes(include, exclude, value ?? ""),
            isDeterministic: true);
        c.CreateFunction("text_any", (string? filter, string? value) => TextCriteria.AnyOf(filter, value ?? "", emptyMatches: true), isDeterministic: true);
        c.CreateFunction("all_words", (string? filter, string? value) => TextCriteria.AllWords(filter, value ?? ""), isDeterministic: true);
        c.CreateFunction("is_shortlisted", (string? value) => JobFields.IsShortListed(value), isDeterministic: true);
        c.CreateFunction("norm_title", (string? title) => JobFields.NormalizeTitle(title ?? ""), isDeterministic: true);
    }

    // ---------- small helpers ----------

    public static SqliteCommand Command(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static int Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, sql, tx, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static long Count(SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args) =>
        Convert.ToInt64(Scalar(c, sql, tx, args) ?? 0L, CultureInfo.InvariantCulture);

    public static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    /// <summary>The time format used throughout the database (sorts as text): 2026-12-15T10:00:00Z.</summary>
    public static string Stamp(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    public static string Stamp(DateTimeOffset t) => Stamp(t.UtcDateTime);

    public static DateTime? ParseStamp(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;

    // ---------- settings and change tracking ----------

    public string? GetSetting(string key)
    {
        using var c = Open();
        return Scalar(c, "SELECT value FROM settings WHERE key = $k", null, ("$k", key)) as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var c = Open();
        SetSetting(c, null, key, value);
    }

    public static void SetSetting(SqliteConnection c, SqliteTransaction? tx, string key, string? value)
    {
        if (value is null) Exec(c, "DELETE FROM settings WHERE key = $k", tx, ("$k", key));
        else Exec(c, "INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", tx, ("$k", key), ("$v", value));
    }

    /// <summary>Records that jobs or AI results changed (read by the scheduled export, also across processes).</summary>
    public static void MarkChanged(SqliteConnection c, SqliteTransaction? tx) =>
        Exec(c, "UPDATE meta SET value = CAST(value AS INTEGER) + 1 WHERE key = 'data_version'", tx);

    /// <summary>A number that grows whenever jobs or AI results change.</summary>
    public long DataVersion()
    {
        using var c = Open();
        return Count(c, "SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'data_version'");
    }

    // ---------- schema ----------

    private static void Migrate(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        Exec(c, Schema, tx);
        Exec(c, "INSERT OR IGNORE INTO meta(key, value) VALUES('data_version', '0')", tx);
        Exec(c, "INSERT OR IGNORE INTO meta(key, value) VALUES('schema_version', $v)", tx, ("$v", SchemaVersion.ToString(CultureInfo.InvariantCulture)));

        // Columns added after the first database version.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = Command(c, "PRAGMA table_info(jobs)", tx))
        using (var r = info.ExecuteReader())
            while (r.Read()) columns.Add(r.GetString(1));
        if (!columns.Contains("status")) Exec(c, "ALTER TABLE jobs ADD COLUMN status TEXT; ALTER TABLE jobs ADD COLUMN status_utc TEXT;", tx);
        var statusColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = Command(c, "PRAGMA table_info(site_status)", tx))
        using (var r = info.ExecuteReader())
            while (r.Read()) statusColumns.Add(r.GetString(1));
        if (!statusColumns.Contains("last_full_utc")) Exec(c, "ALTER TABLE site_status ADD COLUMN last_full_utc TEXT", tx); // the last read of a whole listing
        if (!statusColumns.Contains("ack")) // the user dismissed the current failure (until the company works again)
            Exec(c, "ALTER TABLE site_status ADD COLUMN ack INTEGER NOT NULL DEFAULT 0", tx);
        if (!columns.Contains("via")) // the job search (aggregator) a job came through; null for a company's own site
        {
            Exec(c, "ALTER TABLE jobs ADD COLUMN via TEXT", tx);
            Exec(c, "UPDATE jobs SET via = site WHERE site = 'Adzuna' COLLATE NOCASE", tx);
        }
        if (!statusColumns.Contains("etag")) // a one-request listing's version tag, and the URL it's for
            Exec(c, "ALTER TABLE site_status ADD COLUMN etag TEXT; ALTER TABLE site_status ADD COLUMN etag_url TEXT;", tx);
        if (!columns.Contains("description"))
            Exec(c, "ALTER TABLE jobs ADD COLUMN description TEXT; ALTER TABLE jobs ADD COLUMN description_source TEXT; " +
                    "ALTER TABLE jobs ADD COLUMN description_utc TEXT;", tx);
        if (!columns.Contains("salary_estimate"))
        {
            Exec(c, "ALTER TABLE jobs ADD COLUMN salary_estimate INTEGER", tx);
            // Fill it in for jobs analyzed before, from their salary text (no AI calls).
            var rows = new List<(long, string)>();
            using (var cmd = Command(c, "SELECT id, salary FROM jobs WHERE salary IS NOT NULL AND salary <> ''", tx))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
            foreach (var (id, salary) in rows)
                if (Jobs.JobFields.SalaryEstimate(salary) is { } estimate)
                    Exec(c, "UPDATE jobs SET salary_estimate = $e WHERE id = $id", tx, ("$e", estimate), ("$id", id));
        }
        tx.Commit();
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;

        -- One row per job ever seen. The columns are the CSV's; columns added by hand in Excel are kept in extra (JSON).
        CREATE TABLE IF NOT EXISTS jobs(
          id INTEGER PRIMARY KEY,
          job_key TEXT NOT NULL,               -- site|url (or site|jobid|title): identity for AI results, stars, notifications
          dedupe_key TEXT NOT NULL,            -- site|id (or url, or title@location): how the scraper knows a job
          url_key TEXT,                        -- site|url:<url>
          weak_id INTEGER NOT NULL DEFAULT 0,  -- 1 when the id is missing or was mangled by Excel: then the URL also identifies it
          first_seen_utc TEXT NOT NULL,
          site TEXT NOT NULL,
          job_id TEXT,
          title TEXT NOT NULL DEFAULT '',
          norm_title TEXT NOT NULL DEFAULT '',
          company TEXT, location TEXT, department TEXT, url TEXT,
          days_since_posted TEXT,              -- "12", "30+" or NULL, as of first_seen_utc
          posted_days INTEGER,                 -- the number in days_since_posted
          posted_at_least INTEGER NOT NULL DEFAULT 0, -- 1 for "30+"
          removed_utc TEXT,
          misses INTEGER NOT NULL DEFAULT 0,   -- complete listings in a row the job was missing from
          shortlist TEXT,
          shortlisted INTEGER NOT NULL DEFAULT 0,
          title_match TEXT, title_reason TEXT,
          resume_fit INTEGER, resume_relevance TEXT, resume_rationale TEXT,
          context_fit INTEGER, context_relevance TEXT, context_rationale TEXT,
          summary TEXT, seniority TEXT, work_mode TEXT, salary TEXT, key_requirements TEXT, analyzed_utc TEXT,
          extra TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_jobs_key ON jobs(job_key);
        CREATE INDEX IF NOT EXISTS ix_jobs_dedupe ON jobs(dedupe_key);
        CREATE INDEX IF NOT EXISTS ix_jobs_url ON jobs(url_key) WHERE url_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_jobs_site ON jobs(site COLLATE NOCASE);
        CREATE INDEX IF NOT EXISTS ix_jobs_seen ON jobs(first_seen_utc);
        CREATE INDEX IF NOT EXISTS ix_jobs_norm ON jobs(norm_title);
        CREATE INDEX IF NOT EXISTS ix_jobs_short ON jobs(shortlisted) WHERE shortlisted = 1;

        -- Title screening results: one per resume/context version (profile hash) and normalized title.
        CREATE TABLE IF NOT EXISTS title_results(
          profile TEXT NOT NULL, norm_title TEXT NOT NULL, title TEXT NOT NULL, model TEXT,
          match TEXT NOT NULL, reason TEXT, at_utc TEXT NOT NULL,
          PRIMARY KEY(profile, norm_title)) WITHOUT ROWID;

        -- Posting analyses: one per profile hash and job key. result is the analysis as JSON.
        CREATE TABLE IF NOT EXISTS analyses(
          profile TEXT NOT NULL, job_key TEXT NOT NULL, model TEXT, result TEXT NOT NULL,
          posting_source TEXT, posting_problem TEXT, at_utc TEXT NOT NULL,
          PRIMARY KEY(profile, job_key)) WITHOUT ROWID;

        -- Named automations (notifications about new jobs). settings is JSON.
        CREATE TABLE IF NOT EXISTS automations(
          id INTEGER PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 0, settings TEXT NOT NULL,
          since_utc TEXT, position INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);

        -- Jobs each automation has sent (so nothing is sent twice).
        CREATE TABLE IF NOT EXISTS notifications_sent(
          automation_id INTEGER NOT NULL REFERENCES automations(id) ON DELETE CASCADE,
          job_key TEXT NOT NULL, sent_utc TEXT NOT NULL, title TEXT, company TEXT, match TEXT,
          PRIMARY KEY(automation_id, job_key)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_sent_time ON notifications_sent(sent_utc);

        -- Saved filter sets for the table, the export and automations.
        CREATE TABLE IF NOT EXISTS views(
          id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, filter TEXT NOT NULL, sort TEXT, dir TEXT,
          columns TEXT, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);

        -- When each site is next due, so a restart doesn't poll every site at once.
        CREATE TABLE IF NOT EXISTS site_schedule(
          site TEXT PRIMARY KEY COLLATE NOCASE, next_run_utc TEXT, last_run_utc TEXT,
          suspicious INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;

        -- Companies added or changed in the web UI: the site object as JSON, the same as in a site file. A row with the
        -- name of a site from a file replaces that site.
        CREATE TABLE IF NOT EXISTS custom_sites(
          name TEXT PRIMARY KEY COLLATE NOCASE, json TEXT NOT NULL, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL) WITHOUT ROWID;

        -- Employers found through job searches (Adzuna) that aren't set up as companies: what's known about them.
        CREATE TABLE IF NOT EXISTS employers(
          key TEXT PRIMARY KEY, name TEXT NOT NULL, careers_url TEXT, notes TEXT, updated_utc TEXT NOT NULL) WITHOUT ROWID;

        -- Each site's last run: what it found, or why it failed.
        CREATE TABLE IF NOT EXISTS site_status(
          site TEXT PRIMARY KEY COLLATE NOCASE, last_run_utc TEXT, last_ok_utc TEXT, ms INTEGER,
          found INTEGER, listed INTEGER, added INTEGER, complete INTEGER,
          error TEXT, error_utc TEXT, failures INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;

        -- Every scheduled run of a site (the Companies screen's run log): what it found or why it failed, and the steps it
        -- took. The jobs a run added are the site's jobs first seen between started_utc and finished_utc.
        CREATE TABLE IF NOT EXISTS site_runs(
          id INTEGER PRIMARY KEY, site TEXT NOT NULL COLLATE NOCASE, started_utc TEXT NOT NULL, finished_utc TEXT NOT NULL,
          ms INTEGER, ok INTEGER NOT NULL, found INTEGER, listed INTEGER, added INTEGER, complete INTEGER,
          error TEXT, log TEXT);
        CREATE INDEX IF NOT EXISTS site_runs_site ON site_runs(site, id);
        """;
}
