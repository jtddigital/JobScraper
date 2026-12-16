using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using JobScraper.Data;

namespace JobScraper.Matching;

/// <summary>Where the Anthropic API key in use comes from.</summary>
public enum KeySource
{
    None,
    /// <summary>Saved in the Settings panel (kept in the database).</summary>
    Settings,
    /// <summary>The Home Assistant app's "Anthropic API key" option (/data/options.json).</summary>
    HomeAssistant,
    /// <summary>The ANTHROPIC_API_KEY environment variable.</summary>
    Environment,
    /// <summary>An `ant auth login` sign-in (or ANTHROPIC_AUTH_TOKEN), which the SDK reads itself.</summary>
    Profile,
}

/// <summary>What the Settings panel may show about the key: never the key itself.</summary>
public sealed record KeyStatus(bool Saved, string? SavedLast4, KeySource Source, string SourceText, bool HomeAssistantOptionSet,
    bool EnvironmentSet, bool ProfileFound);

/// <summary>A key that can't be saved; the message says why (and never contains the key).</summary>
public sealed class KeyException(string message) : Exception(message);

/// <summary>
/// The Anthropic API key and the client built from it. The key is taken from, in order: the Settings panel (saved in the
/// database), the Home Assistant app's option, the ANTHROPIC_API_KEY environment variable, and finally an
/// <c>ant auth login</c> sign-in, which the SDK's zero-argument client reads by itself. The client is rebuilt when the key
/// changes, so a new key is used by the next AI request without a restart.
/// </summary>
/// <remarks>The key is never logged, returned by the API, written to exports or put in an error message.</remarks>
public sealed class AnthropicCredentials(JobDb db, IConfiguration config)
{
    public const string SettingKey = "anthropic_api_key";

    private readonly Lock _lock = new();
    private AnthropicClient? _client;
    private string? _clientKey;
    private bool _clientBuilt;

    /// <summary>The Home Assistant app's options file (only present in the app).</summary>
    public string OptionsFile => config["HomeAssistant:OptionsFile"] is { Length: > 0 } f ? f : "/data/options.json";

    private string? SavedKey() => Clean(db.GetSetting(SettingKey));

    private string? HomeAssistantKey()
    {
        try
        {
            if (!File.Exists(OptionsFile)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(OptionsFile));
            return doc.RootElement.TryGetProperty("anthropic_api_key", out var v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString()) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? EnvironmentKey() => Clean(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));

    /// <summary>Whether an `ant auth login` profile (or ANTHROPIC_AUTH_TOKEN) is there for the SDK to find.</summary>
    private static bool ProfileFound()
    {
        if (Clean(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN")) is not null) return true;
        var dir = Environment.GetEnvironmentVariable("ANTHROPIC_CONFIG_DIR") is { Length: > 0 } d ? d
            : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Anthropic")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "anthropic");
        var credentials = Path.Combine(dir, "credentials");
        return Directory.Exists(credentials) && Directory.EnumerateFiles(credentials, "*.json").Any();
    }

    /// <summary>The key to use and where it came from; a null key means the SDK finds the credentials itself (or none).</summary>
    public (string? Key, KeySource Source) Resolve()
    {
        if (SavedKey() is { } saved) return (saved, KeySource.Settings);
        if (HomeAssistantKey() is { } ha) return (ha, KeySource.HomeAssistant);
        if (EnvironmentKey() is { } env) return (env, KeySource.Environment);
        return (null, ProfileFound() ? KeySource.Profile : KeySource.None);
    }

    public KeyStatus Status()
    {
        var saved = SavedKey();
        var (_, source) = Resolve();
        return new KeyStatus(saved is not null, saved is null ? null : saved[^4..], source, Describe(source), HomeAssistantKey() is not null,
            EnvironmentKey() is not null, ProfileFound());
    }

    public static string Describe(KeySource source) => source switch
    {
        KeySource.Settings => "the key saved here",
        KeySource.HomeAssistant => "the key in the Home Assistant app's options",
        KeySource.Environment => "the ANTHROPIC_API_KEY environment variable",
        KeySource.Profile => "your ant auth login sign-in",
        _ => "no key",
    };

    /// <summary>The client for AI requests, built from the current key (rebuilt when it changes).</summary>
    public AnthropicClient Client()
    {
        var (key, _) = Resolve();
        lock (_lock)
        {
            if (_clientBuilt && _clientKey == key) return _client!;
            _client = Create(key);
            _clientKey = key;
            _clientBuilt = true;
            return _client;
        }
    }

    // A key given explicitly; otherwise the zero-argument client, which reads ANTHROPIC_API_KEY or the `ant auth login` profile.
    private static AnthropicClient Create(string? key) => key is null ? new AnthropicClient() : new AnthropicClient { ApiKey = key };

    /// <summary>Saves a key in the Settings (it wins over every other source). Throws <see cref="KeyException"/>.</summary>
    public void Save(string? key)
    {
        var k = Clean(key) ?? throw new KeyException("Paste your Anthropic API key first.");
        if (k.Any(char.IsWhiteSpace) || k.Length is < 20 or > 400)
            throw new KeyException("That doesn't look like an API key. Copy it again from the Claude Console (it starts with sk-ant-).");
        if (!k.StartsWith("sk-ant-", StringComparison.Ordinal))
            throw new KeyException("Anthropic API keys start with sk-ant-. Copy the key again from the Claude Console.");
        db.SetSetting(SettingKey, k);
    }

    public void Remove() => db.SetSetting(SettingKey, null);

    /// <summary>The outcome of checking a key with a free call (listing the models; no Messages request).</summary>
    public sealed record CheckResult(bool Ok, string Message, int Models, KeySource Source);

    /// <summary>
    /// Checks <paramref name="candidate"/> (a key typed but not saved) or else the key in use, by listing the models the key
    /// can use. This costs nothing.
    /// </summary>
    public async Task<CheckResult> CheckAsync(string? candidate, CancellationToken ct)
    {
        var typed = Clean(candidate);
        var (key, source) = typed is null ? Resolve() : (typed, KeySource.Settings);
        if (typed is null && source == KeySource.None)
            return new CheckResult(false, "There's no key to check yet: add your API key above.", 0, source);
        var secret = key ?? "";
        string Safe(string message) => secret.Length > 0 ? message.Replace(secret, "[key]", StringComparison.Ordinal) : message;
        var client = typed is null ? Client() : Create(typed);
        try
        {
            var page = await client.Models.List(cancellationToken: ct);
            var count = page.Items.Count;
            var which = typed is null ? Describe(source) : "This key";
            return new CheckResult(true, $"{Capitalize(which)} works: it can use {count} Claude model{(count == 1 ? "" : "s")}.", count, source);
        }
        catch (AnthropicUnauthorizedException)
        {
            return new CheckResult(false, "The key was rejected (401): it's wrong, was deleted, or belongs to a disabled workspace. " +
                                          "Copy a current key from the Claude Console.", 0, source);
        }
        catch (Anthropic4xxException ex)
        {
            return new CheckResult(false, Safe($"The API refused the check: {ex.Message}"), 0, source);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AnthropicException)
        {
            return new CheckResult(false, Safe($"Couldn't reach the Anthropic API: {ex.Message}"), 0, source);
        }
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string? Clean(string? key) => string.IsNullOrWhiteSpace(key) ? null : key.Trim();
}

/// <summary>
/// The AI settings in use: appsettings.json's "Ai" section with the choices made in the Settings panel on top (models,
/// efforts, the automatic screening limit), so they can be changed without editing files (e.g. in the Home Assistant app).
/// </summary>
public sealed class AiSettings(Microsoft.Extensions.Options.IOptions<AiOptions> options, JobDb db)
{
    public const string SettingKey = "ai_settings";
    public static readonly string[] Efforts = ["low", "medium", "high", "max"];
    public static readonly string[] Models = ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>What the Settings panel can change; null means "as in appsettings.json".</summary>
    public sealed record Overrides(string? TitleModel, string? TitleEffort, string? Model, string? AnalysisEffort, double? AutoScreenDailyLimitUsd);

    public AiOptions Defaults => options.Value;

    public Overrides Saved() => db.GetSetting(SettingKey) is { } json ? JsonSerializer.Deserialize<Overrides>(json, Json) ?? Empty : Empty;

    private static readonly Overrides Empty = new(null, null, null, null, null);

    /// <summary>The settings in use now (a fresh copy each time, so a change applies to the next run).</summary>
    public AiOptions Current
    {
        get
        {
            var o = JsonSerializer.Deserialize<AiOptions>(JsonSerializer.Serialize(options.Value, Json), Json)!;
            var s = Saved();
            if (s.TitleModel is { } tm) o.TitleModel = tm;
            if (s.TitleEffort is { } te) o.TitleEffort = te;
            if (s.Model is { } m) o.Model = m;
            if (s.AnalysisEffort is { } ae) o.AnalysisEffort = ae;
            if (s.AutoScreenDailyLimitUsd is { } limit) o.AutoScreenDailyLimitUsd = limit;
            return o;
        }
    }

    /// <summary>Saves the choices; a value equal to appsettings.json's is stored as "default". Throws <see cref="KeyException"/>.</summary>
    public void Save(Overrides next)
    {
        var d = options.Value;
        string? Model(string? v, string fallback)
        {
            v = (v ?? "").Trim();
            if (v.Length == 0 || v == fallback) return null;
            if (!System.Text.RegularExpressions.Regex.IsMatch(v, "^claude-[a-z0-9.-]{2,60}$")) throw new KeyException($"\"{v}\" isn't a Claude model id.");
            return v;
        }
        string? Effort(string? v, string fallback)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v.Length == 0 || v == fallback) return null;
            return Efforts.Contains(v) ? v : throw new KeyException($"Effort must be one of {string.Join(", ", Efforts)}.");
        }
        double? limit = next.AutoScreenDailyLimitUsd is { } l
            ? l is < 0 or > 1000 ? throw new KeyException("Keep the daily limit between $0 and $1,000.") : Math.Round(l, 2)
            : null;
        if (limit == d.AutoScreenDailyLimitUsd) limit = null;
        var saved = new Overrides(Model(next.TitleModel, d.TitleModel), Effort(next.TitleEffort, d.TitleEffort), Model(next.Model, d.Model),
            Effort(next.AnalysisEffort, d.AnalysisEffort), limit);
        db.SetSetting(SettingKey, saved == Empty ? null : JsonSerializer.Serialize(saved, Json));
    }
}
