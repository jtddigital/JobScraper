using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobScraper.Jobs;
using JobScraper.Matching;
using Microsoft.Extensions.Options;

namespace JobScraper.Automation;

/// <summary>What happens on its own when the scraper finds new jobs. Changed in the web UI; kept in output/settings.json.</summary>
public sealed record AutomationSettings
{
    /// <summary>Screen the titles of new jobs with Claude shortly after they're found (only titles never screened).</summary>
    public bool AutoScreen { get; init; }

    public WebhookSettings Webhook { get; init; } = new();
}

/// <summary>Where notifications about new jobs go: Home Assistant, ntfy, Pushcut, Pushover, IFTTT or any webhook.</summary>
public sealed record WebhookSettings
{
    public bool Enabled { get; init; }

    /// <summary>homeassistant, ntfy, pushcut, pushover, ifttt or webhook; decides the request's format.</summary>
    public string Service { get; init; } = "homeassistant";

    /// <summary>
    /// The address to POST to: a Home Assistant webhook (http://HOST:8123/api/webhook/ID), an ntfy topic
    /// (https://ntfy.sh/TOPIC), a Pushcut notification's webhook, an IFTTT Webhooks trigger, or any URL. Not used for Pushover.
    /// These addresses contain secrets.
    /// </summary>
    public string Url { get; init; } = "";

    /// <summary>ntfy: an access token for a protected topic (optional). Pushover: the application's API token.</summary>
    public string Token { get; init; } = "";

    /// <summary>Pushover: your user key.</summary>
    public string UserKey { get; init; } = "";

    /// <summary>Notify about every new job as soon as it's found, without waiting for its title to be screened.</summary>
    public bool EveryNewJob { get; init; }

    /// <summary>Otherwise, the TitleMatch values that notify.</summary>
    public string[] Matches { get; init; } = ["High", "Medium"];

    /// <summary>More conditions on the job's other columns; all of them must hold.</summary>
    public NotifyFilter Filter { get; init; } = new();

    /// <summary>One call per batch of jobs, instead of one per job.</summary>
    public bool Summary { get; init; }

    /// <summary>Only jobs first seen from this time on are sent. Set when notifications are turned on or their filter changes.</summary>
    public DateTime? SinceUtc { get; init; }
}

/// <summary>
/// Conditions on a job's columns for notifications (the title match is in <see cref="WebhookSettings"/>). Text conditions
/// take alternatives separated by commas: "remote, boston" matches either, and every word of one alternative must appear.
/// An empty condition matches everything.
/// </summary>
public sealed record NotifyFilter
{
    public string Title { get; init; } = "";
    public string TitleExclude { get; init; } = "";
    public string Company { get; init; } = "";
    public string CompanyExclude { get; init; } = "";
    public string Location { get; init; } = "";
    public string LocationExclude { get; init; } = "";

    /// <summary>Posted at most this many days before it was found; null for any age.</summary>
    public int? PostedWithinDays { get; init; }

    /// <summary>With <see cref="PostedWithinDays"/>: also jobs whose site gives no posting date.</summary>
    public bool IncludeUndated { get; init; } = true;

    /// <summary>"yes": only jobs on your shortlist; "no": only jobs not on it; "": either.</summary>
    public string Starred { get; init; } = "";

    /// <summary>Only jobs analyzed with at least this resume fit (they wait for the analysis); null for any.</summary>
    public int? MinResumeFit { get; init; }

    /// <summary>Only jobs analyzed with at least this context fit; null for any.</summary>
    public int? MinContextFit { get; init; }

    public NotifyFilter Normalized() => this with
    {
        Title = Clean(Title), TitleExclude = Clean(TitleExclude), Company = Clean(Company), CompanyExclude = Clean(CompanyExclude),
        Location = Clean(Location), LocationExclude = Clean(LocationExclude),
        PostedWithinDays = PostedWithinDays is { } d ? Math.Clamp(d, 0, 365) : null,
        Starred = Starred is "yes" or "no" ? Starred : "",
        MinResumeFit = MinResumeFit is { } r ? Math.Clamp(r, 0, 100) : null,
        MinContextFit = MinContextFit is { } c ? Math.Clamp(c, 0, 100) : null,
    };

    /// <summary>Whether a CSV row meets every condition.</summary>
    public bool Accepts(CsvTable table, string[] row)
    {
        var title = table.Get(row, "Title");
        var company = $"{table.Get(row, "Company")} {table.Get(row, "Site")}";
        var location = table.Get(row, "Location");
        if (!TextCriteria.Passes(Title, TitleExclude, title)) return false;
        if (!TextCriteria.Passes(Company, CompanyExclude, company)) return false;
        if (!TextCriteria.Passes(Location, LocationExclude, location)) return false;

        if (PostedWithinDays is { } within)
        {
            var posted = table.Get(row, "DaysSincePosted").Trim();
            if (posted.Length == 0) { if (!IncludeUndated) return false; }
            else if (posted.EndsWith('+') || !int.TryParse(posted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) || days > within)
                return false; // "30+" is older than any choice offered
        }

        if (Starred.Length > 0 && AiRunner.IsShortListed(table.Get(row, CsvJobStore.ShortListColumn)) != (Starred == "yes")) return false;
        if (MinResumeFit is { } minResume && !(Fit(table.Get(row, "ResumeFit")) >= minResume)) return false;
        if (MinContextFit is { } minContext && !(Fit(table.Get(row, "ContextFit")) >= minContext)) return false;
        return true;
    }

    /// <summary>No conditions set.</summary>
    [JsonIgnore]
    public bool IsEmpty => this == new NotifyFilter();

    private static int? Fit(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Clean(string? s) => string.Join(", ", TextCriteria.Alternatives(s));
}

/// <summary>Raised by the scraper and the AI runs, so automation can react without polling.</summary>
public sealed class JobEvents
{
    /// <summary>The scraper recorded new jobs.</summary>
    public event Action? JobsAdded;

    /// <summary>AI results (title matches, analyses) were written into the CSV.</summary>
    public event Action? ResultsWritten;

    public void OnJobsAdded() => JobsAdded?.Invoke();

    public void OnResultsWritten() => ResultsWritten?.Invoke();
}

/// <summary>A setting the UI sent can't be saved; the message says why.</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>Loads and saves <see cref="AutomationSettings"/> (output/settings.json, next to the jobs CSV).</summary>
public sealed class AutomationStore
{
    public static readonly string[] MatchValues = ["High", "Medium", "Low", "None"];
    public static readonly string[] Services = ["homeassistant", "ntfy", "pushcut", "pushover", "ifttt", "webhook"];
    public const string PushoverApi = "https://api.pushover.net/1/messages.json";

    /// <summary>Trims the fields and fills in what the service implies (e.g. Pushover's fixed address).</summary>
    public static WebhookSettings Normalize(WebhookSettings w)
    {
        var service = Services.Contains(w.Service ?? "") ? w.Service! : "homeassistant";
        var url = service == "pushover" ? PushoverApi : (w.Url ?? "").Trim();
        return w with
        {
            Service = service, Url = url, Token = (w.Token ?? "").Trim(), UserKey = (w.UserKey ?? "").Trim(),
            Matches = MatchValues.Where(m => (w.Matches ?? []).Contains(m, StringComparer.OrdinalIgnoreCase)).ToArray(),
            Filter = (w.Filter ?? new NotifyFilter()).Normalized(),
        };
    }

    /// <summary>What's missing or wrong for sending with these settings, or null.</summary>
    public static string? Problem(WebhookSettings w)
    {
        if (w.Service == "pushover")
            return w.UserKey.Length == 0 || w.Token.Length == 0 ? "Enter your Pushover user key and an application's API token." : null;
        if (w.Url.Length == 0)
            return w.Service switch
            {
                "homeassistant" => "Paste the webhook URL from Home Assistant first.",
                "ntfy" => "Enter the ntfy topic URL first, like https://ntfy.sh/your-topic.",
                "pushcut" => "Paste the webhook URL of your Pushcut notification first.",
                "ifttt" => "Paste your IFTTT webhook URL first.",
                _ => "Enter the URL to send to first.",
            };
        if (!(Uri.TryCreate(w.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            return "The URL must start with http:// or https://.";
        if (w.Service == "ntfy" && uri.AbsolutePath.Trim('/').Length == 0)
            return "Add the topic to the URL, like https://ntfy.sh/your-topic.";
        return null;
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _lock = new();
    private AutomationSettings _current;

    public AutomationStore(IOptions<ScraperOptions> scraper, IHostEnvironment env, ILogger<AutomationStore> logger)
    {
        var csv = scraper.Value.OutputCsv;
        var full = Path.GetFullPath(Path.IsPathRooted(csv) ? csv : Path.Combine(env.ContentRootPath, csv));
        FilePath = Path.Combine(Path.GetDirectoryName(full)!, "settings.json");
        _current = new AutomationSettings();
        if (!File.Exists(FilePath)) return;
        try
        {
            _current = JsonSerializer.Deserialize<AutomationSettings>(File.ReadAllText(FilePath), Json) ?? new AutomationSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning("Could not read {File}, so automation is off until it's saved again: {Error}", FilePath, ex.Message);
        }
    }

    public string FilePath { get; }

    public AutomationSettings Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Raised after settings are saved.</summary>
    public event Action<AutomationSettings>? Changed;

    /// <summary>Validates and saves. Throws <see cref="SettingsException"/> with a message for the UI.</summary>
    public AutomationSettings Save(AutomationSettings next)
    {
        var w = Normalize(next.Webhook ?? new WebhookSettings());
        var url = w.Url;
        var matches = w.Matches;
        if ((w.Enabled || url.Length > 0 && w.Service != "pushover") && Problem(w) is { } problem && (w.Enabled || !problem.EndsWith("first.")))
            throw new SettingsException(problem);
        if (w.Enabled && !w.EveryNewJob && matches.Length == 0)
            throw new SettingsException("Pick at least one title match to notify about, or choose every new job.");

        AutomationSettings saved;
        lock (_lock)
        {
            var old = _current.Webhook;
            var filter = w.Filter;
            var filterChanged = w.EveryNewJob != old.EveryNewJob || !matches.SequenceEqual(MatchValues.Where(old.Matches.Contains))
                                || filter != old.Filter;
            // Only jobs found after notifications are turned on (or their filter changes) are sent, so turning them on
            // doesn't announce every job already in the list.
            var since = w.Enabled && (!old.Enabled || filterChanged || old.SinceUtc is null) ? DateTime.UtcNow : old.SinceUtc;
            saved = next with { Webhook = w with { Url = url, Matches = matches, Filter = filter, SinceUtc = since } };
            var temp = FilePath + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(saved, Json));
            File.Move(temp, FilePath, overwrite: true);
            _current = saved;
        }
        Changed?.Invoke(saved);
        return saved;
    }
}
