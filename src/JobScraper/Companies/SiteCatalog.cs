using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobScraper.Data;
using JobScraper.Templates;
using Microsoft.Extensions.Options;

namespace JobScraper.Companies;

/// <summary>
/// One configured company (a site to scrape). <see cref="Raw"/> is the site object as written (preset and vars, or a full
/// template); <see cref="Template"/> is what the scraper runs, or null when the object has a problem (<see cref="Error"/>).
/// </summary>
public sealed record SiteEntry(
    string Name, string? Company, string? Preset, bool Enabled, int? IntervalMinutes,
    /// <summary>shipped (the app's sites folder), yours (your own sites folder) or app (added on the Companies screen).</summary>
    string Source,
    string? File, bool ChangedHere, JsonObject Raw, SiteTemplate? Template, string? Error);

/// <summary>A site file that couldn't be read at all.</summary>
public sealed record SiteFileError(string File, string Message);

/// <summary>A company from a site file that was deleted on the Companies screen (its file can't be changed; it can be restored).</summary>
public sealed record DeletedCompany(string Name, string? Company, string Source, string? File);

public sealed record CatalogSnapshot(IReadOnlyList<SiteEntry> Entries, IReadOnlyList<SiteFileError> FileErrors, IReadOnlyDictionary<string, JsonObject> Presets)
{
    public IReadOnlyList<DeletedCompany> Deleted { get; init; } = [];

    public IReadOnlyList<SiteTemplate> Templates => [.. Entries.Where(e => e.Template is not null).Select(e => e.Template!)];

    public SiteEntry? Find(string name) => Entries.FirstOrDefault(e => e.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A change on the Companies screen can't be made; the message says why.</summary>
public sealed class CompanyException(string message) : Exception(message);

/// <summary>
/// The companies to scrape: the site files (<see cref="ScraperOptions.SitesDirectory"/>, then
/// <see cref="ScraperOptions.ExtraSitesDirectory"/>), then the companies added or changed on the Companies screen (the
/// custom_sites table), each replacing an earlier one with the same name. Read again whenever it's asked for, so edits to
/// the files apply without a restart.
/// </summary>
public sealed class SiteCatalog(JobDb db, TemplateLoader loader, IOptions<ScraperOptions> options, IHostEnvironment env, ILogger<SiteCatalog> logger)
{
    private const string AppSource = "(added on the Companies screen)";
    private readonly ConcurrentDictionary<string, byte> _runNow = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _logLock = new();
    private HashSet<string> _logged = [];

    public string ResolvePath(string p) => Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p);

    private CatalogSnapshot? _cached;
    private DateTime _cachedAt;

    /// <summary>How long a read of the site files is reused: the Companies screen and the schedule ask often.</summary>
    public static TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The companies, read from the site files and the database at most every <see cref="CacheFor"/> (edits to the files
    /// apply within seconds; a change made here applies at once).
    /// </summary>
    public CatalogSnapshot Load()
    {
        var cached = _cached;
        if (cached is not null && DateTime.UtcNow - _cachedAt < CacheFor) return cached;
        var fresh = Read();
        (_cached, _cachedAt) = (fresh, DateTime.UtcNow);
        return fresh;
    }

    /// <summary>Drops the cached read (after a change made here).</summary>
    public void Invalidate() => _cached = null;

    private CatalogSnapshot Read()
    {
        var o = options.Value;
        var presets = loader.LoadPresets(o, ResolvePath);
        var byName = new Dictionary<string, SiteEntry>(StringComparer.OrdinalIgnoreCase);
        var fileErrors = new List<SiteFileError>();

        void ReadDir(string dir, string source)
        {
            if (!Directory.Exists(dir)) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Order())
            {
                var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                List<JsonObject> objects;
                try
                {
                    objects = TemplateLoader.ReadSiteObjects(file);
                }
                catch (Exception ex)
                {
                    fileErrors.Add(new SiteFileError(rel, ex.Message));
                    continue;
                }
                foreach (var raw in objects)
                {
                    var entry = Entry(raw, presets, source, rel, false, file);
                    if (entry.Name.Length == 0)
                    {
                        fileErrors.Add(new SiteFileError(rel, "A site has no \"name\"."));
                        continue;
                    }
                    if (!seen.Add(entry.Name)) fileErrors.Add(new SiteFileError(rel, $"\"{entry.Name}\" is defined more than once; the last one is used."));
                    byName[entry.Name] = entry;
                }
            }
        }

        ReadDir(ResolvePath(o.SitesDirectory), "shipped");
        if (!string.IsNullOrWhiteSpace(o.ExtraSitesDirectory)) ReadDir(ResolvePath(o.ExtraSitesDirectory), "yours");

        var deleted = new List<DeletedCompany>();
        foreach (var (name, json) in CustomRows())
        {
            JsonObject raw;
            try
            {
                raw = TemplateLoader.ParseSiteObject(json);
            }
            catch (Exception ex)
            {
                fileErrors.Add(new SiteFileError($"{name} {AppSource}", ex.Message));
                continue;
            }
            byName.TryGetValue(name, out var file);
            if (raw["deleted"] is JsonValue dv && dv.TryGetValue<bool>(out var isDeleted) && isDeleted)
            {
                // A company from a file, deleted here: not listed or checked.
                byName.Remove(name);
                if (file is not null) deleted.Add(new DeletedCompany(file.Name, file.Company, file.Source, file.File));
                continue;
            }
            byName[name] = Entry(raw, presets, file?.Source ?? "app", file?.File, file is not null, AppSource);
        }

        var entries = byName.Values.OrderBy(e => e.Company ?? e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        LogProblems(entries, fileErrors);
        return new CatalogSnapshot(entries, fileErrors, presets) { Deleted = [.. deleted.OrderBy(d => d.Company ?? d.Name, StringComparer.OrdinalIgnoreCase)] };
    }

    private static SiteEntry Entry(JsonObject raw, IReadOnlyDictionary<string, JsonObject> presets, string source, string? file, bool changedHere, string sourceFile)
    {
        var name = Str(raw, "name")?.Trim() ?? "";
        SiteTemplate? template = null;
        string? error = null;
        try
        {
            template = TemplateLoader.Resolve(raw, presets, sourceFile);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException)
        {
            error = ex.Message;
        }
        var enabled = raw["enabled"] is JsonValue v && v.TryGetValue<bool>(out var on) ? on : true;
        var interval = raw["intervalMinutes"] is JsonValue iv && iv.TryGetValue<int>(out var m) ? m : (int?)null;
        return new SiteEntry(name, Str(raw, "company") ?? template?.Company, Str(raw, "preset"), enabled, interval, source, file, changedHere, raw, template, error);
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Logs each new problem once (the catalog is read every 30 seconds).</summary>
    private void LogProblems(List<SiteEntry> entries, List<SiteFileError> fileErrors)
    {
        var now = entries.Where(e => e.Error is not null).Select(e => $"{e.Name}: {e.Error}").Concat(fileErrors.Select(f => $"{f.File}: {f.Message}")).ToHashSet();
        lock (_logLock)
        {
            foreach (var p in now.Where(p => !_logged.Contains(p))) logger.LogError("Site configuration problem: {Problem}", p);
            _logged = now;
        }
    }

    private List<(string Name, string Json)> CustomRows()
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT name, json FROM custom_sites ORDER BY name");
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, string)>();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1)));
        return rows;
    }

    // ---------- changes ----------

    /// <summary>
    /// Adds a company (<paramref name="existingName"/> null) or changes one. The site object must work: a preset that
    /// exists, every var it needs, and so on. A company's name can't change, since its jobs are recorded under it.
    /// </summary>
    public SiteEntry Save(JsonObject raw, string? existingName)
    {
        raw = (JsonObject)raw.DeepClone();
        var name = Str(raw, "name")?.Trim() ?? "";
        if (name.Length == 0) throw new CompanyException("Give the company a name (\"name\").");
        if (name.Length > 100) throw new CompanyException("Keep the name under 100 characters.");
        raw["name"] = name;
        var snapshot = Load();
        if (existingName is null)
        {
            if (snapshot.Find(name) is not null) throw new CompanyException($"There's already a company named \"{name}\". Pick it in the list to change it.");
        }
        else if (!existingName.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new CompanyException("A company's name can't change: its jobs are recorded under it. Add it again under the new name instead.");

        try
        {
            TemplateLoader.Resolve(raw, snapshot.Presets, AppSource);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException)
        {
            throw new CompanyException(ex.Message);
        }
        Upsert(name, raw);
        return Load().Find(name)!;
    }

    /// <summary>Turns a company's scraping on or off (kept as a change made here, also for a company from a file).</summary>
    public SiteEntry SetEnabled(string name, bool on)
    {
        var e = Load().Find(name) ?? throw new CompanyException("That company no longer exists.");
        var raw = (JsonObject)e.Raw.DeepClone();
        if (on) raw.Remove("enabled");
        else raw["enabled"] = false;
        Upsert(e.Name, raw);
        return Load().Find(e.Name)!;
    }

    /// <summary>
    /// Removes what was saved here: a company added here goes (its jobs stay in the list); a company from a file goes back
    /// to the file's settings. Returns what happened, or null when there was nothing saved here.
    /// </summary>
    public string? Remove(string name)
    {
        var e = Load().Find(name);
        using var c = db.Open();
        if (JobDb.Exec(c, "DELETE FROM custom_sites WHERE name = $n", null, ("$n", name.Trim())) == 0) return null;
        Invalidate();
        return e is { ChangedHere: true } ? "reverted" : "removed";
    }

    /// <summary>
    /// Deletes a company: one added here is removed; one from a site file is marked deleted here (the file is part of the
    /// app and isn't changed) and can be restored. Either way it's no longer checked, and its jobs stay in the list.
    /// </summary>
    public string Delete(string name)
    {
        var e = Load().Find(name) ?? throw new CompanyException("That company no longer exists.");
        if (e.Source == "app")
        {
            using var c = db.Open();
            JobDb.Exec(c, "DELETE FROM custom_sites WHERE name = $n", null, ("$n", e.Name));
            Invalidate();
            return "removed";
        }
        Upsert(e.Name, new JsonObject { ["name"] = e.Name, ["deleted"] = true });
        return "deleted";
    }

    /// <summary>Brings back a company from a site file that was deleted here, with the file's settings.</summary>
    public void Restore(string name)
    {
        if (!Load().Deleted.Any(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new CompanyException("That company isn't deleted.");
        using var c = db.Open();
        JobDb.Exec(c, "DELETE FROM custom_sites WHERE name = $n", null, ("$n", name.Trim()));
        Invalidate();
    }

    private void Upsert(string name, JsonObject raw)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        using var c = db.Open();
        JobDb.Exec(c, """
            INSERT INTO custom_sites(name, json, created_utc, updated_utc) VALUES($n, $j, $now, $now)
            ON CONFLICT(name) DO UPDATE SET json = excluded.json, updated_utc = excluded.updated_utc
            """, null, ("$n", name), ("$j", raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true })), ("$now", now));
        Invalidate();
    }

    // ---------- run now ----------

    /// <summary>Asks the scraper to run a company at its next tick (within <see cref="ScraperOptions.TickSeconds"/>).</summary>
    public void RequestRun(string name) => _runNow[name.Trim()] = 0;

    public IReadOnlyList<string> TakeRunRequests()
    {
        var names = _runNow.Keys.ToList();
        foreach (var n in names) _runNow.TryRemove(n, out _);
        return names;
    }

    public bool RunRequested(string name) => _runNow.ContainsKey(name);

    // ---------- presets ----------

    /// <summary>What each preset needs: the vars its placeholders use that it doesn't give a default for, and its first comment.</summary>
    public IReadOnlyList<PresetInfo> Presets()
    {
        var o = options.Value;
        var list = new List<PresetInfo>();
        foreach (var dir in new[] { o.PresetsDirectory, o.ExtraPresetsDirectory }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(ResolvePath))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order())
            {
                var text = File.ReadAllText(file);
                var name = Path.GetFileNameWithoutExtension(file);
                var defaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "name" };
                try
                {
                    if (TemplateLoader.ParseSiteObject(text)["vars"] is JsonObject v) defaults.UnionWith(v.Select(p => p.Key));
                }
                catch (Exception)
                {
                    continue;
                }
                var needs = System.Text.RegularExpressions.Regex.Matches(text, @"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")
                    .Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var hint = string.Join(" ", text.Split('\n').Select(l => l.Trim()).TakeWhile(l => l.StartsWith("//") || l is "{" or "")
                    .Where(l => l.StartsWith("//")).Select(l => l.TrimStart('/').Trim()));
                list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                list.Add(new PresetInfo(name, [.. needs.Where(n => !defaults.Contains(n))], [.. needs.Where(n => defaults.Contains(n) && n != "name")], hint));
            }
        }
        return [.. list.OrderBy(p => p.Name)];
    }
}

public sealed record PresetInfo(string Name, string[] Needs, string[] Optional, string Hint);
