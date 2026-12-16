using System.Globalization;
using System.Text.Json;
using JobScraper.Automation;
using JobScraper.Data;
using JobScraper.Matching;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace JobScraper.HomeAssistant;

/// <summary>Running as the Home Assistant app: its options file, and the one-time import of data from the PC version.</summary>
public static class HomeAssistantApp
{
    public static string OptionsFile(IConfiguration config) =>
        config["HomeAssistant:OptionsFile"] is { Length: > 0 } f ? f : "/data/options.json";

    /// <summary>Applies the app's options that affect configuration (log level). The API key option is read where it's used.</summary>
    public static void Configure(IConfigurationManager config)
    {
        var file = OptionsFile(config);
        if (!File.Exists(file)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.TryGetProperty("log_level", out var level) && level.GetString() is { } l)
            {
                var value = l.ToLowerInvariant() switch
                {
                    "debug" => "Debug", "warning" => "Warning", "error" => "Error", _ => "Information",
                };
                config["Logging:LogLevel:Default"] = value;
                config["Logging:LogLevel:JobScraper"] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Console.Error.WriteLine($"Couldn't read {file}: {ex.Message}");
        }
    }

    /// <summary>
    /// Imports data copied over from the PC version, once: if one of the import folders exists (by default
    /// <c>/config/import</c> or <c>/share/jobscraper-import</c>) holding a <c>jobscraper.db</c>, or the older
    /// <c>output/</c> files, and/or an <c>ai/</c> folder (resume, context, history), it's copied into place and the folder
    /// is renamed so it isn't imported again. A database here already is kept beside it as <c>.before-import-&lt;time&gt;</c>.
    /// The API key isn't imported: enter it in Settings.
    /// </summary>
    public static void ImportIfPresent(IConfiguration config, ScraperOptions o, AiOptions ai, Func<string, string> resolve, ILogger logger)
    {
        var folders = (config["HomeAssistant:ImportFolders"] is { Length: > 0 } f ? f : "/config/import;/share/jobscraper-import")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var folder in folders.Where(Directory.Exists))
        {
            try
            {
                Import(folder, o, ai, resolve, logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                logger.LogError("Importing {Folder} failed: {Error}. Nothing was renamed; fix the problem and restart to try again.", folder, ex.Message);
            }
            return; // one import per start
        }
    }

    /// <summary>resume.pdf/.docx/.md/.txt or context.* (the example outline excepted).</summary>
    private static bool IsProfileFile(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return (name.StartsWith("resume.", StringComparison.Ordinal) || name.StartsWith("context.", StringComparison.Ordinal))
               && !name.EndsWith(".example.md", StringComparison.Ordinal)
               && CandidateProfile.FileExtensions.Contains(Path.GetExtension(name));
    }

    private static void Import(string folder, ScraperOptions o, AiOptions ai, Func<string, string> resolve, ILogger logger)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string? Find(params string[] relative) => relative.Select(r => Path.Combine(folder, r)).FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));

        var db = resolve(o.Database);
        var outputDir = Path.GetDirectoryName(Path.GetFullPath(resolve(o.OutputCsv)))!;
        var sourceDb = Find("jobscraper.db", "output/jobscraper.db");
        var legacyDir = Find("output/jobs.csv") is not null ? Path.Combine(folder, "output") : Find("jobs.csv") is not null ? folder : null;
        var aiDir = Find("ai", "Ai", "AI")
                    // A resume or context put straight into the import folder counts too.
                    ?? (Directory.EnumerateFiles(folder).Any(IsProfileFile) ? folder : null);
        if (sourceDb is null && legacyDir is null && aiDir is null)
        {
            logger.LogWarning("Import folder {Folder} has no jobscraper.db, output/ or ai/ folder; nothing to import", folder);
            return;
        }
        logger.LogInformation("Importing the data in {Folder}", folder);

        if (sourceDb is not null || legacyDir is not null)
        {
            // Keep what's here, beside it, instead of overwriting it.
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(db + suffix)) File.Move(db + suffix, $"{db}.before-import-{stamp}{suffix}");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(db))!);
        }

        if (sourceDb is not null)
        {
            // Copy through SQLite (from a scratch copy, so a -wal file next to it is included and the source isn't touched).
            var scratch = Path.Combine(Path.GetTempPath(), "jobscraper-import-" + stamp);
            Directory.CreateDirectory(scratch);
            try
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    if (File.Exists(sourceDb + suffix)) File.Copy(sourceDb + suffix, Path.Combine(scratch, "jobscraper.db" + suffix));
                using (var source = new SqliteConnection($"Data Source={Path.Combine(scratch, "jobscraper.db")};Pooling=False"))
                using (var target = new SqliteConnection($"Data Source={db};Pooling=False"))
                {
                    source.Open();
                    target.Open();
                    source.BackupDatabase(target);
                    using var cmd = target.CreateCommand();
                    // Not imported: the API key (enter it in Settings), and the schedule (so sites are spread out again).
                    cmd.CommandText = $"DELETE FROM settings WHERE key = '{Matching.AnthropicCredentials.SettingKey}'; UPDATE site_schedule SET next_run_utc = NULL;";
                    cmd.ExecuteNonQuery();
                }
                logger.LogInformation("Imported the database {File}", sourceDb);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(scratch, recursive: true); } catch (IOException) { }
            }
        }
        else if (legacyDir is not null)
        {
            // The files of the CSV version: the database's first start imports them (see LegacyImport).
            Directory.CreateDirectory(Path.Combine(outputDir, "ai"));
            foreach (var name in new[] { "jobs.csv", "settings.json", "notifications.jsonl", "ai/title-screen.jsonl", "ai/analysis.jsonl" })
            {
                var from = Path.Combine(legacyDir, name);
                if (File.Exists(from)) File.Copy(from, Path.Combine(outputDir, name), overwrite: true);
            }
            logger.LogInformation("Copied the CSV version's files from {Folder}; they're imported into the database now", legacyDir);
        }

        if (aiDir is not null)
        {
            // Resume, context and their history.
            var resume = Path.GetDirectoryName(Path.GetFullPath(resolve(ai.ResumePath)))!;
            var history = Path.GetFullPath(resolve(ai.HistoryPath));
            Directory.CreateDirectory(resume);
            foreach (var file in Directory.EnumerateFiles(aiDir))
            {
                var name = Path.GetFileName(file);
                if (IsProfileFile(file)) File.Copy(file, Path.Combine(resume, name.ToLowerInvariant()), overwrite: true);
            }
            var sourceHistory = Directory.EnumerateDirectories(aiDir).FirstOrDefault(d => Path.GetFileName(d).Equals("history", StringComparison.OrdinalIgnoreCase));
            if (sourceHistory is not null)
                foreach (var file in Directory.EnumerateFiles(sourceHistory, "*", SearchOption.AllDirectories))
                {
                    var to = Path.Combine(history, Path.GetRelativePath(sourceHistory, file).ToLowerInvariant());
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    if (!File.Exists(to)) File.Copy(file, to);
                }
            logger.LogInformation("Imported your resume, context and their history from {Folder}", aiDir);
        }

        var done = $"{folder.TrimEnd('/', '\\')}.imported-{stamp}";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(resolve(ai.ResumePath)))!);
        Directory.Move(folder, done);
        logger.LogInformation("Import finished; the folder was renamed to {Folder} so it isn't imported again", done);
    }
}

/// <summary>
/// Publishes three sensors to Home Assistant (in the app only): new jobs today, new High matches today, and the last scrape.
/// </summary>
public sealed class HassSensors(HassApi hass, JobDb db, ScraperStatus status, JobEvents events, ILogger<HassSensors> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        events.JobsAdded += Wake;
        events.ResultsWritten += Wake;
        return base.StartAsync(cancellationToken);
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!hass.Available) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await PublishAsync(stoppingToken);
                }
                catch (SqliteException ex)
                {
                    logger.LogDebug("Sensors not updated: {Error}", ex.Message);
                }
                if (await _wake.WaitAsync(TimeSpan.FromMinutes(5), stoppingToken))
                    await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); // let a burst settle
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var midnight = JobDb.Stamp(DateTime.Today.ToUniversalTime()); // local midnight (the app gets Home Assistant's time zone)
        long today, high;
        using (var c = db.Open())
        {
            today = JobDb.Count(c, "SELECT count(*) FROM jobs WHERE first_seen_utc >= $m", null, ("$m", midnight));
            high = JobDb.Count(c, "SELECT count(*) FROM jobs WHERE first_seen_utc >= $m AND title_match = 'High'", null, ("$m", midnight));
        }
        await hass.SetStateAsync("sensor.jobscraper_new_jobs_today", today.ToString(CultureInfo.InvariantCulture),
            new { friendly_name = "JobScraper new jobs today", unit_of_measurement = "jobs", icon = "mdi:briefcase-plus", state_class = "measurement" }, ct);
        await hass.SetStateAsync("sensor.jobscraper_new_high_matches_today", high.ToString(CultureInfo.InvariantCulture),
            new { friendly_name = "JobScraper new High matches today", unit_of_measurement = "jobs", icon = "mdi:briefcase-check", state_class = "measurement" }, ct);
        if (status.LastPollUtc is { } last)
            await hass.SetStateAsync("sensor.jobscraper_last_scrape", last.ToString("o", CultureInfo.InvariantCulture),
                new { friendly_name = "JobScraper last scrape", device_class = "timestamp", icon = "mdi:web-sync", last_site = status.LastSite }, ct);
    }
}
