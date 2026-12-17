using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace JobScraper.Templates;

/// <summary>
/// Loads site templates from disk. A site file can either be a complete template, or reference a preset
/// (a shared template for an ATS platform such as Greenhouse or Workday) and supply only <c>vars</c>:
/// <code>{ "name": "Stripe", "preset": "greenhouse", "vars": { "board": "stripe" } }</code>
/// The preset is deep-merged underneath the site file (site values win), then <c>{{var}}</c> placeholders
/// are replaced everywhere. A site file may also hold a JSON array of such objects.
/// </summary>
public sealed partial class TemplateLoader(ILogger<TemplateLoader> logger)
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")]
    private static partial Regex VarPattern();

    /// <summary>Loads every <c>*.json</c> in <paramref name="sitesDir"/>. Bad files are logged and skipped.</summary>
    public IReadOnlyList<SiteTemplate> LoadAll(string sitesDir, string presetsDir)
    {
        var presets = LoadPresets(presetsDir);
        var sites = new List<SiteTemplate>();

        if (!Directory.Exists(sitesDir))
        {
            logger.LogWarning("Sites directory {Dir} does not exist", sitesDir);
            return sites;
        }

        foreach (var file in Directory.EnumerateFiles(sitesDir, "*.json", SearchOption.AllDirectories).Order())
        {
            try
            {
                sites.AddRange(LoadFile(file, presets));
            }
            catch (Exception ex)
            {
                logger.LogError("Skipping site template {File}: {Error}", file, ex.Message);
            }
        }

        var dupes = sites.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1);
        foreach (var d in dupes)
            logger.LogWarning("Site name {Name} is defined more than once; dedupe keys will collide", d.Key);

        return sites;
    }

    /// <summary>
    /// The configured sites: <see cref="ScraperOptions.SitesDirectory"/>, plus <see cref="ScraperOptions.ExtraSitesDirectory"/>
    /// when set (e.g. the Home Assistant app's config folder). A site in the extra folder replaces a shipped site of the same
    /// name, and a preset in <see cref="ScraperOptions.ExtraPresetsDirectory"/> replaces the shipped preset of the same name.
    /// </summary>
    public IReadOnlyList<SiteTemplate> LoadConfigured(ScraperOptions o, Func<string, string> resolve)
    {
        var presets = LoadPresets(resolve(o.PresetsDirectory));
        if (!string.IsNullOrWhiteSpace(o.ExtraPresetsDirectory))
            foreach (var (name, preset) in LoadPresets(resolve(o.ExtraPresetsDirectory))) presets[name] = preset;

        var sites = LoadFrom(resolve(o.SitesDirectory), presets, warnMissing: true);
        if (!string.IsNullOrWhiteSpace(o.ExtraSitesDirectory))
        {
            var extra = LoadFrom(resolve(o.ExtraSitesDirectory), presets, warnMissing: false);
            var names = extra.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            sites = [.. sites.Where(s => !names.Contains(s.Name)), .. extra];
        }
        return sites;
    }

    private List<SiteTemplate> LoadFrom(string dir, IReadOnlyDictionary<string, JsonObject> presets, bool warnMissing)
    {
        var sites = new List<SiteTemplate>();
        if (!Directory.Exists(dir))
        {
            if (warnMissing) logger.LogWarning("Sites directory {Dir} does not exist", dir);
            return sites;
        }
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Order())
        {
            try
            {
                sites.AddRange(LoadFile(file, presets));
            }
            catch (Exception ex)
            {
                logger.LogError("Skipping site template {File}: {Error}", file, ex.Message);
            }
        }
        return sites;
    }

    /// <summary>Loads a single site file (throws on any error). Used by the <c>test</c> command.</summary>
    public IReadOnlyList<SiteTemplate> LoadFile(string file, string presetsDir) => LoadFile(file, LoadPresets(presetsDir));

    private static List<SiteTemplate> LoadFile(string file, IReadOnlyDictionary<string, JsonObject> presets)
    {
        var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: DocOptions)
                   ?? throw new InvalidDataException("File is empty.");
        var entries = root is JsonArray arr ? arr.Select(n => n!.AsObject()) : [root.AsObject()];
        return entries.Select(e => Resolve(e, presets, file)).ToList();
    }

    /// <summary>The presets in use: the shipped ones, replaced by name by those in <see cref="ScraperOptions.ExtraPresetsDirectory"/>.</summary>
    public Dictionary<string, JsonObject> LoadPresets(ScraperOptions o, Func<string, string> resolve)
    {
        var presets = LoadPresets(resolve(o.PresetsDirectory));
        if (!string.IsNullOrWhiteSpace(o.ExtraPresetsDirectory))
            foreach (var (name, preset) in LoadPresets(resolve(o.ExtraPresetsDirectory))) presets[name] = preset;
        return presets;
    }

    /// <summary>The site objects in a site file, as written (before presets are merged in). Throws on a file that isn't valid JSON.</summary>
    public static List<JsonObject> ReadSiteObjects(string file)
    {
        var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: DocOptions) ?? throw new InvalidDataException("File is empty.");
        return root is JsonArray arr ? arr.Select(n => n as JsonObject ?? throw new InvalidDataException("Expected an object.")).ToList() : [root.AsObject()];
    }

    /// <summary>Parses a site object written by hand (comments and trailing commas allowed).</summary>
    public static JsonObject ParseSiteObject(string json) =>
        JsonNode.Parse(json, documentOptions: DocOptions) as JsonObject ?? throw new InvalidDataException("Expected a JSON object: { \"name\": ... }.");

    private Dictionary<string, JsonObject> LoadPresets(string presetsDir)
    {
        var presets = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(presetsDir)) return presets;

        foreach (var file in Directory.EnumerateFiles(presetsDir, "*.json"))
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(file), documentOptions: DocOptions)!.AsObject();
                presets[Path.GetFileNameWithoutExtension(file)] = node;
            }
            catch (Exception ex)
            {
                logger.LogError("Skipping preset {File}: {Error}", file, ex.Message);
            }
        }
        return presets;
    }

    /// <summary>Merges a raw site object with its preset, substitutes vars and validates the result.</summary>
    public static SiteTemplate Resolve(JsonObject site, IReadOnlyDictionary<string, JsonObject> presets, string sourceFile)
    {
        site = (JsonObject)site.DeepClone();
        JsonObject merged;

        if (site["preset"]?.GetValue<string>() is { } presetName)
        {
            if (!presets.TryGetValue(presetName, out var preset))
                throw new InvalidDataException($"Unknown preset '{presetName}'. Known: {string.Join(", ", presets.Keys)}");
            merged = (JsonObject)preset.DeepClone();
            DeepMerge(merged, site);
        }
        else
        {
            merged = site;
        }

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (merged["vars"] is JsonObject v)
            foreach (var (key, value) in v)
                vars[key] = value is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "";
        if (merged["name"]?.GetValue<string>() is { } n) vars.TryAdd("name", n);

        merged.Remove("preset");
        merged.Remove("vars");
        merged.Remove("$schema");
        merged.Remove("description");

        Substitute(merged, vars, sourceFile);

        var template = merged.Deserialize<SiteTemplate>(JsonOptions)
                       ?? throw new InvalidDataException("Template deserialized to null.");
        template.SourceFile = sourceFile;
        Validate(template);
        return template;
    }

    /// <summary>Recursively copies <paramref name="overlay"/> onto <paramref name="target"/>; objects merge, everything else replaces.</summary>
    private static void DeepMerge(JsonObject target, JsonObject overlay)
    {
        foreach (var (key, value) in overlay)
        {
            if (value is JsonObject overlayObj && target[key] is JsonObject targetObj)
                DeepMerge(targetObj, overlayObj);
            else
                target[key] = value?.DeepClone();
        }
    }

    private static void Substitute(JsonNode? node, Dictionary<string, string> vars, string sourceFile)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (obj[key] is JsonValue val && val.TryGetValue<string>(out var s))
                        obj[key] = ReplaceVars(s, vars, sourceFile);
                    else
                        Substitute(obj[key], vars, sourceFile);
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue val && val.TryGetValue<string>(out var s))
                        arr[i] = ReplaceVars(s, vars, sourceFile);
                    else
                        Substitute(arr[i], vars, sourceFile);
                }
                break;
        }
    }

    private static string ReplaceVars(string input, Dictionary<string, string> vars, string sourceFile) =>
        VarPattern().Replace(input, m => vars.TryGetValue(m.Groups[1].Value, out var v)
            ? v
            : throw new InvalidDataException($"Template variable '{{{{{m.Groups[1].Value}}}}}' has no value in 'vars' ({sourceFile})."));

    private static void Validate(SiteTemplate t)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(t.Name)) problems.Add("'name' is required");
        if (string.IsNullOrWhiteSpace(t.Request.Url)) problems.Add("'request.url' is required");
        if (t.Type is not ("json" or "html" or "xml" or "js")) problems.Add($"'type' must be 'json', 'html', 'xml' or 'js', not '{t.Type}'");
        if (!t.Fields.ContainsKey("title")) problems.Add("'fields.title' is required");
        if (!t.Fields.ContainsKey("id") && !t.Fields.ContainsKey("url")) problems.Add("'fields' needs an 'id' or 'url' to dedupe on");
        foreach (var key in t.Fields.Keys.Where(k => !Jobs.JobPosting.FieldNames.Contains(k, StringComparer.OrdinalIgnoreCase)))
            problems.Add($"unknown field '{key}' (allowed: {string.Join(", ", Jobs.JobPosting.FieldNames)})");
        if (t.Detail is { } d)
        {
            if (d.Type is not ("json" or "html" or "jsonld")) problems.Add($"'detail.type' must be json, html or jsonld, not '{d.Type}'");
            if (d.Fields.Count == 0) problems.Add("'detail.fields' is empty");
            foreach (var key in d.Fields.Keys.Where(k => !Jobs.JobPosting.DetailFieldNames.Contains(k, StringComparer.OrdinalIgnoreCase)))
                problems.Add($"'detail.fields' can set {string.Join(", ", Jobs.JobPosting.DetailFieldNames)}, not '{key}'");
            foreach (var key in d.When.Keys.Where(k => !Jobs.JobPosting.FieldNames.Contains(k, StringComparer.OrdinalIgnoreCase)))
                problems.Add($"unknown field '{key}' in 'detail.when'");
        }
        if (problems.Count > 0) throw new InvalidDataException(string.Join("; ", problems));
    }
}
