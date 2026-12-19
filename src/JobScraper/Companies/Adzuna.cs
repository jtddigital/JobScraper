using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using JobScraper.Data;

namespace JobScraper.Companies;

/// <summary>Where the Adzuna key in use came from.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AdzunaKeySource>))]
public enum AdzunaKeySource { None, Settings, HomeAssistant, Environment }

public sealed record AdzunaKeyStatus(bool Saved, string? AppId, string? KeyLast4, AdzunaKeySource Source, string SourceText, bool HomeAssistantOptionSet, bool EnvironmentSet);

/// <summary>
/// The Adzuna API's app ID and key (developer.adzuna.com), like the Anthropic key: saved in Settings (wins), else the Home
/// Assistant app's options (adzuna_app_id, adzuna_app_key), else ADZUNA_APP_ID / ADZUNA_APP_KEY. The key is added to
/// Adzuna requests only when they're sent (see <see cref="Authorize"/>), so it never appears in settings, run logs or errors.
/// </summary>
public sealed class AdzunaCredentials(JobDb db, IConfiguration config, IHttpClientFactory httpFactory)
{
    public const string IdSetting = "adzuna_app_id";
    public const string KeySetting = "adzuna_app_key";

    /// <summary>Adzuna's API (a test fake can stand in: Adzuna:BaseUrl).</summary>
    public string BaseUrl => (config["Adzuna:BaseUrl"] is { Length: > 0 } b ? b : "https://api.adzuna.com").TrimEnd('/');

    private string OptionsFile => config["HomeAssistant:OptionsFile"] is { Length: > 0 } f ? f : "/data/options.json";

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private (string? Id, string? Key) Saved() => (Clean(db.GetSetting(IdSetting)), Clean(db.GetSetting(KeySetting)));

    private (string? Id, string? Key) HomeAssistant()
    {
        try
        {
            if (!File.Exists(OptionsFile)) return (null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(OptionsFile));
            string? Get(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString()) : null;
            return (Get("adzuna_app_id"), Get("adzuna_app_key"));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static (string? Id, string? Key) Env() =>
        (Clean(Environment.GetEnvironmentVariable("ADZUNA_APP_ID")), Clean(Environment.GetEnvironmentVariable("ADZUNA_APP_KEY")));

    /// <summary>The app ID and key to use (both, or neither), and where they came from.</summary>
    public (string? Id, string? Key, AdzunaKeySource Source) Resolve()
    {
        foreach (var (pair, source) in new[] { (Saved(), AdzunaKeySource.Settings), (HomeAssistant(), AdzunaKeySource.HomeAssistant), (Env(), AdzunaKeySource.Environment) })
            if (pair.Id is not null && pair.Key is not null) return (pair.Id, pair.Key, source);
        return (null, null, AdzunaKeySource.None);
    }

    public AdzunaKeyStatus Status()
    {
        var (id, key, source) = Resolve();
        var saved = Saved();
        return new AdzunaKeyStatus(saved.Key is not null, id, key is null ? null : key.Length >= 4 ? key[^4..] : key, source, Describe(source),
            HomeAssistant().Key is not null, Env().Key is not null);
    }

    public static string Describe(AdzunaKeySource s) => s switch
    {
        AdzunaKeySource.Settings => "the key saved here",
        AdzunaKeySource.HomeAssistant => "the key in the Home Assistant app's options",
        AdzunaKeySource.Environment => "the ADZUNA_APP_ID and ADZUNA_APP_KEY environment variables",
        _ => "no key",
    };

    public void Save(string? id, string? key)
    {
        id = Clean(id);
        key = Clean(key);
        if (id is null || key is null) throw new CompanyException("Enter both the app ID and the app key from your Adzuna developer account.");
        if (id.Length > 100 || key.Length > 200 || id.Any(char.IsWhiteSpace) || key.Any(char.IsWhiteSpace))
            throw new CompanyException("That doesn't look like an Adzuna app ID and key.");
        db.SetSetting(IdSetting, id);
        db.SetSetting(KeySetting, key);
    }

    public void Remove()
    {
        db.SetSetting(IdSetting, null);
        db.SetSetting(KeySetting, null);
    }

    /// <summary>The request URL with the app ID and key added (they're never in the template, logs or errors).</summary>
    public Uri Authorize(Uri uri)
    {
        var (id, key, _) = Resolve();
        if (id is null || key is null) throw new HttpRequestException("Add your Adzuna app ID and key in Settings (or the Home Assistant app's options) first.");
        var sep = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        return new Uri(uri + $"{sep}app_id={Uri.EscapeDataString(id)}&app_key={Uri.EscapeDataString(key)}");
    }

    /// <summary>Tries an ID and key (or the ones in use) with a one-result search: a single request.</summary>
    public async Task<(bool Ok, string Message)> CheckAsync(string? id, string? key, string country, CancellationToken ct)
    {
        id = Clean(id);
        key = Clean(key);
        if (id is null || key is null)
        {
            var r = Resolve();
            (id, key) = (r.Id, r.Key);
        }
        if (id is null || key is null) return (false, "Enter the app ID and key first.");
        var url = $"{BaseUrl}/v1/api/jobs/{Uri.EscapeDataString(country)}/search/1?results_per_page=1&content-type=application/json" +
                  $"&app_id={Uri.EscapeDataString(id)}&app_key={Uri.EscapeDataString(key)}";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await httpFactory.CreateClient(Scraping.SiteScraper.HttpClientName).GetAsync(url, cts.Token);
            var body = await Scraping.HttpText.ReadAsync(resp.Content, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var count = JsonNode.Parse(body)?["count"]?.GetValue<long>() ?? 0;
                return (true, $"It works: Adzuna has {count:N0} jobs in this country.");
            }
            return ((int)resp.StatusCode is 401 or 403) || body.Contains("AUTH_FAIL", StringComparison.OrdinalIgnoreCase)
                ? (false, "Adzuna didn't accept this app ID and key.")
                : (false, $"Adzuna answered HTTP {(int)resp.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return (false, "Adzuna couldn't be reached: " + (ex is TaskCanceledException ? "no answer in 20 seconds" : ex.Message));
        }
    }
}

/// <summary>One Adzuna search: keywords (what), words to leave out, a place and a distance in km.</summary>
public sealed record AdzunaSearch(string? What, string? Exclude, string? Where, int? Distance);

/// <summary>
/// The Adzuna searches, kept as one company named "Adzuna" (a site using the adzuna preset, one partition per search): so
/// a job found by several searches is one job, and the company shows on the Companies screen with its jobs and run log.
/// </summary>
public sealed class AdzunaSearches(SiteCatalog catalog, AdzunaCredentials credentials)
{
    public const string SiteName = "Adzuna";
    public static readonly string[] Countries = ["us", "gb", "ca", "au", "de", "fr", "nl", "in", "sg", "nz", "za", "at", "be", "br", "ch", "es", "it", "mx", "pl"];

    public sealed record State(bool Exists, bool Enabled, string Country, int Days, List<AdzunaSearch> Searches);

    public State Read()
    {
        var e = catalog.Load().Find(SiteName);
        if (e is null) return new State(false, false, "us", 30, []);
        var vars = e.Raw["vars"] as JsonObject;
        var country = vars?["country"]?.GetValue<string>() ?? "us";
        var days = int.TryParse(vars?["days"]?.ToString(), out var d) ? d : 30;
        var searches = (e.Raw["request"]?["partitions"] as JsonArray ?? []).Select(p => FromQuery(p?.GetValue<string>() ?? "")).ToList();
        return new State(true, e.Enabled, country, days, searches);
    }

    /// <summary>Saves the searches as the "Adzuna" company (added, or changed), and asks for its first check.</summary>
    public State Save(string? country, int? days, IEnumerable<AdzunaSearch> searches)
    {
        country = (country ?? "us").Trim().ToLowerInvariant();
        if (!Countries.Contains(country)) throw new CompanyException("Pick one of Adzuna's countries.");
        var list = searches.Select(s => s with
        {
            What = s.What?.Trim(), Exclude = s.Exclude?.Trim(), Where = s.Where?.Trim(), Distance = s.Distance is > 0 ? Math.Min(s.Distance.Value, 500) : null,
        }).Where(s => !string.IsNullOrEmpty(s.What) || !string.IsNullOrEmpty(s.Where)).Distinct().ToList();
        if (list.Count == 0) throw new CompanyException("Add at least one search with keywords or a place.");
        if (list.Count > 10) throw new CompanyException("Keep it to 10 searches: each one uses part of Adzuna's request allowance.");
        var maxDays = Math.Clamp(days ?? 30, 1, 90);

        var vars = new JsonObject { ["country"] = country, ["days"] = maxDays.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (credentials.BaseUrl != "https://api.adzuna.com") vars["api"] = credentials.BaseUrl;
        var raw = new JsonObject
        {
            ["name"] = SiteName, ["company"] = SiteName, ["preset"] = "adzuna", ["vars"] = vars,
            ["request"] = new JsonObject { ["partitions"] = new JsonArray([.. list.Select(s => (JsonNode?)ToQuery(s))]) },
        };
        var existing = catalog.Load().Find(SiteName);
        if (existing is { Enabled: false }) raw["enabled"] = false;
        var saved = catalog.Save(raw, existing is null ? null : SiteName);
        if (saved.Enabled) catalog.RequestRun(SiteName);
        return Read();
    }

    public static string ToQuery(AdzunaSearch s)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.What)) parts.Add("what=" + Uri.EscapeDataString(s.What));
        if (!string.IsNullOrEmpty(s.Exclude)) parts.Add("what_exclude=" + Uri.EscapeDataString(s.Exclude));
        if (!string.IsNullOrEmpty(s.Where)) parts.Add("where=" + Uri.EscapeDataString(s.Where));
        if (s.Distance is { } d && !string.IsNullOrEmpty(s.Where)) parts.Add("distance=" + d);
        return string.Join("&", parts);
    }

    public static AdzunaSearch FromQuery(string q)
    {
        var p = HttpUtility.ParseQueryString(q);
        return new AdzunaSearch(p["what"], p["what_exclude"], p["where"], int.TryParse(p["distance"], out var d) ? d : null);
    }
}
