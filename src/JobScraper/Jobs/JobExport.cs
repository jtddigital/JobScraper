using System.Globalization;
using System.Text;
using System.Text.Json;
using JobScraper.Data;

namespace JobScraper.Jobs;

/// <summary>A saved filter set, usable in the table, the export and automations.</summary>
public sealed record SavedView(long Id, string Name, JobFilter Filter, string? Sort, string? Dir, string[]? Columns, DateTime UpdatedUtc);

/// <summary>What to export: which jobs (<see cref="Source"/>), in which order, and which columns.</summary>
/// <remarks>
/// <see cref="Source"/>: "current" or "custom" use <see cref="Filter"/>; "view" uses the saved view <see cref="ViewId"/>;
/// "all" exports every job. <see cref="Columns"/>: "all", "table", or a list of column names (see <see cref="JobExport.ColumnNames"/>).
/// </remarks>
public sealed record ExportSpec
{
    public string Source { get; init; } = "current";
    public long? ViewId { get; init; }
    public JobFilter? Filter { get; init; }
    public string? Sort { get; init; }
    public string? Dir { get; init; }
    public JsonElement? Columns { get; init; }

    /// <summary>For "current" and "custom": a name for the file (e.g. the saved view the table shows) instead of a description.</summary>
    public string? Name { get; init; }
}

/// <summary>A resolved export: the filter, order, columns and a descriptive file name.</summary>
public sealed record ExportPlan(JobFilter Filter, string? Sort, string? Dir, IReadOnlyList<string> Columns, string FileName, string Description);

/// <summary>
/// Writes jobs as CSV that opens cleanly in Excel: UTF-8 with a byte-order mark, and text that looks like a formula kept as
/// text (see <see cref="CsvTable.Escape"/>). Rows are streamed from the database, so any number of jobs uses little memory.
/// </summary>
public sealed class JobExport(JobDb db, SavedViews views)
{
    /// <summary>The columns the table shows, in a useful order for a spreadsheet.</summary>
    public static readonly string[] TableColumns =
        ["ShortList", "Status", "Title", "Company", "Location", "DaysSincePosted", "FirstSeenUtc", "TitleMatch", "TitleReason", "ResumeFit", "ContextFit",
         "SalaryEstimate", "RemovedUtc", "Url"];

    /// <summary>Every column, in the CSV's order, then columns that were added by hand (in Excel) before the database.</summary>
    public IReadOnlyList<string> ColumnNames() => [.. JobColumns.All.Select(c => c.Csv), .. ExtraColumns()];

    public IReadOnlyList<string> ExtraColumns()
    {
        var json = db.GetSetting("extra_columns");
        return json is null ? [] : JsonSerializer.Deserialize<string[]>(json) ?? [];
    }

    /// <summary>Works out the jobs, columns and file name of an export. Throws <see cref="ArgumentException"/> with a message.</summary>
    public ExportPlan Resolve(ExportSpec spec, DateTime nowLocal)
    {
        JobFilter filter;
        string? sort = spec.Sort, dir = spec.Dir;
        string description;
        string[]? viewColumns = null;
        switch (spec.Source)
        {
            case "all":
                filter = new JobFilter();
                description = "all jobs";
                sort ??= "found";
                dir ??= "asc";
                break;
            case "view":
                var view = (spec.ViewId is { } id ? views.Get(id) : null) ?? throw new ArgumentException("That saved view no longer exists.");
                filter = view.Filter;
                sort ??= view.Sort;
                dir ??= view.Dir;
                viewColumns = view.Columns;
                description = view.Name;
                break;
            default:
                filter = (spec.Filter ?? new JobFilter()).Normalized();
                description = spec.Name is { Length: > 0 } name ? name.Trim() : filter.Describe();
                break;
        }

        var all = ColumnNames();
        IReadOnlyList<string> columns;
        if (spec.Columns is { ValueKind: JsonValueKind.Array } list)
        {
            var wanted = list.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            columns = wanted.Select(w => all.FirstOrDefault(a => a.Equals(w, StringComparison.OrdinalIgnoreCase))).OfType<string>().Distinct().ToList();
            if (columns.Count == 0) throw new ArgumentException("Pick at least one column.");
        }
        else
        {
            var choice = spec.Columns is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
            columns = choice switch
            {
                "table" => TableColumns,
                "all" => all,
                _ => viewColumns is { Length: > 0 } vc ? vc.Where(c => all.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList() : all,
            };
        }
        return new ExportPlan(filter, sort, dir, columns, FileName(description, nowLocal), description);
    }

    /// <summary>"JobScraper - High+Medium, title IT - 2026-12-15 1430.csv", safe on every file system.</summary>
    public static string FileName(string description, DateTime nowLocal)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var clean = new string(description.Select(ch => invalid.Contains(ch) || char.IsControl(ch) ? ' ' : ch).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.');
        if (clean.Length > 80) clean = clean[..80].TrimEnd(' ', ',', '.');
        if (clean.Length == 0) clean = "jobs";
        return $"JobScraper - {clean} - {nowLocal.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}.csv";
    }

    public long Count(JobFilter filter)
    {
        var args = new List<(string, object?)>();
        var where = JobSql.Where(filter, args, DateTime.UtcNow);
        using var c = db.Open();
        return JobDb.Count(c, $"SELECT count(*) FROM jobs WHERE {where}", null, [.. args]);
    }

    /// <summary>Streams the export to <paramref name="output"/> (BOM, header, rows). Returns the number of rows written.</summary>
    public async Task<long> WriteAsync(ExportPlan plan, Stream output, CancellationToken ct)
    {
        var args = new List<(string, object?)>();
        var where = JobSql.Where(plan.Filter, args, DateTime.UtcNow);
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        await writer.WriteLineAsync(CsvTable.FormatRow(plan.Columns));

        var sqlColumns = plan.Columns.Select(c => JobColumns.SqlOf(c)).ToArray();
        var needsExtra = sqlColumns.Any(c => c is null);
        var select = string.Join(", ", sqlColumns.Select(c => c ?? "NULL")) + (needsExtra ? ", extra" : "");
        using var conn = db.Open();
        using var cmd = JobDb.Command(conn, $"SELECT {select} FROM jobs WHERE {where} ORDER BY {JobSql.OrderBy(plan.Sort, plan.Dir)}", null, [.. args]);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var cells = new string?[plan.Columns.Count];
        long rows = 0;
        while (await r.ReadAsync(ct))
        {
            Dictionary<string, string>? extra = null;
            if (needsExtra && !r.IsDBNull(cells.Length))
                extra = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(cells.Length));
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = sqlColumns[i] is null
                    ? extra?.FirstOrDefault(kv => kv.Key.Equals(plan.Columns[i], StringComparison.OrdinalIgnoreCase)).Value
                    : r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
            }
            await writer.WriteLineAsync(CsvTable.FormatRow(cells));
            if (++rows % 2000 == 0) await writer.FlushAsync(ct);
        }
        await writer.FlushAsync(ct);
        return rows;
    }

    /// <summary>Writes the export to a file: to a temporary file first, then renamed over the target.</summary>
    public async Task<long> WriteFileAsync(ExportPlan plan, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".writing";
        long rows;
        await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            rows = await WriteAsync(plan, file, ct);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        return rows;
    }
}

/// <summary>Named filter sets (the views table).</summary>
public sealed class SavedViews(JobDb db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Raised after a view is saved or deleted (automations that follow a view update from it).</summary>
    public event Action? Changed;

    public IReadOnlyList<SavedView> List()
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT id, name, filter, sort, dir, columns, updated_utc FROM views ORDER BY name COLLATE NOCASE");
        using var r = cmd.ExecuteReader();
        var list = new List<SavedView>();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public SavedView? Get(long id) => List().FirstOrDefault(v => v.Id == id);

    public SavedView? Find(string name) => List().FirstOrDefault(v => v.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static SavedView Read(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), JsonSerializer.Deserialize<JobFilter>(r.GetString(2), Json)?.Normalized() ?? new JobFilter(),
        JobDb.Str(r, 3), JobDb.Str(r, 4), JobDb.Str(r, 5) is { } cols ? JsonSerializer.Deserialize<string[]>(cols, Json) : null,
        JobDb.ParseStamp(r.GetString(6)) ?? DateTime.MinValue);

    /// <summary>
    /// Saves a view: updates <paramref name="id"/>, or the view with the same name, or adds one. Throws
    /// <see cref="ArgumentException"/> with a message for the UI.
    /// </summary>
    public SavedView Save(long? id, string? name, JobFilter? filter, string? sort, string? dir, string[]? columns)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("Give the view a name.");
        if (name.Length > 80) throw new ArgumentException("Keep the name under 80 characters.");
        var f = JsonSerializer.Serialize((filter ?? new JobFilter()).Normalized(), Json);
        sort = JobSql.NormalizeSort(sort, dir); // e.g. "match:desc,title:asc": the direction is part of it
        dir = null;
        var cols = columns is { Length: > 0 } ? JsonSerializer.Serialize(columns, Json) : null;
        var now = JobDb.Stamp(DateTime.UtcNow);

        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var same = JobDb.Scalar(c, "SELECT id FROM views WHERE name = $n", tx, ("$n", name)) is long existing ? existing : (long?)null;
        if (id is { } i && same is { } s && s != i) throw new ArgumentException($"There's already a view named \"{name}\".");
        var target = id ?? same;
        if (target is { } t)
        {
            if (JobDb.Exec(c, "UPDATE views SET name = $n, filter = $f, sort = $s, dir = $d, columns = $c, updated_utc = $now WHERE id = $id", tx,
                    ("$n", name), ("$f", f), ("$s", sort), ("$d", dir), ("$c", cols), ("$now", now), ("$id", t)) == 0)
                throw new ArgumentException("That view no longer exists.");
        }
        else
        {
            JobDb.Exec(c, "INSERT INTO views(name, filter, sort, dir, columns, created_utc, updated_utc) VALUES($n, $f, $s, $d, $c, $now, $now)", tx,
                ("$n", name), ("$f", f), ("$s", sort), ("$d", dir), ("$c", cols), ("$now", now));
            target = JobDb.Count(c, "SELECT last_insert_rowid()", tx);
        }
        tx.Commit();
        var saved = Get(target!.Value)!;
        Changed?.Invoke();
        return saved;
    }

    public bool Delete(long id)
    {
        bool deleted;
        using (var c = db.Open())
            deleted = JobDb.Exec(c, "DELETE FROM views WHERE id = $id", null, ("$id", id)) > 0;
        if (deleted) Changed?.Invoke();
        return deleted;
    }
}

/// <summary>
/// Keeps output/jobs.csv up to date: every 10 minutes, when jobs or AI results changed, every job is written to it (all
/// columns, in the order they were found). On by default; turned off in the web UI's Export panel. A file kept open by
/// Excel is skipped and tried again next time. Excel edits to the file are not read back.
/// </summary>
public sealed class ScheduledExport(JobDb db, JobExport export, Microsoft.Extensions.Options.IOptions<ScraperOptions> options, IHostEnvironment env,
    ILogger<ScheduledExport> logger) : BackgroundService
{
    public const string EnabledKey = "scheduled_export";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private DateTime? _lastUtc, _nextUtc;
    private long _lastRows;
    private string? _lastError;

    public string FilePath => Path.GetFullPath(Path.IsPathRooted(options.Value.OutputCsv) ? options.Value.OutputCsv : Path.Combine(env.ContentRootPath, options.Value.OutputCsv));

    public bool Enabled => db.GetSetting(EnabledKey) != "false";

    public void SetEnabled(bool on) => db.SetSetting(EnabledKey, on ? "true" : "false");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); // let the scraper and the web UI start first
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken);
                lock (_lock) _nextUtc = DateTime.UtcNow + Every;
                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Writes jobs.csv if it's on and something changed since the last export. Returns whether it wrote.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct, bool force = false)
    {
        if (!force && !Enabled) return false;
        try
        {
            var version = db.DataVersion();
            if (!force && db.GetSetting("scheduled_export_version") == version.ToString(CultureInfo.InvariantCulture) && File.Exists(FilePath))
                return false;
            var plan = export.Resolve(new ExportSpec { Source = "all", Columns = JsonSerializer.SerializeToElement("all") }, DateTime.Now);
            var rows = await export.WriteFileAsync(plan, FilePath, ct);
            db.SetSetting("scheduled_export_version", version.ToString(CultureInfo.InvariantCulture));
            lock (_lock)
            {
                _lastUtc = DateTime.UtcNow;
                _lastRows = rows;
                _lastError = null;
            }
            logger.LogInformation("Exported {Rows:N0} jobs to {File}", rows, FilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _lastError = $"Couldn't write {Path.GetFileName(FilePath)} (open in Excel?); trying again in 10 minutes.";
            logger.LogWarning("Scheduled export: couldn't write {File}: {Error}", FilePath, ex.Message);
            return false;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            lock (_lock) _lastError = $"Couldn't read the database: {ex.Message}";
            logger.LogWarning("Scheduled export failed: {Error}", ex.Message);
            return false;
        }
    }

    public object Status()
    {
        lock (_lock)
            return new { enabled = Enabled, file = FilePath, everyMinutes = (int)Every.TotalMinutes, lastUtc = _lastUtc, lastRows = _lastRows, nextUtc = _nextUtc, lastError = _lastError };
    }
}
