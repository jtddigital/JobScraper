using System.Text.Json;
using System.Text.Json.Serialization;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Automation;

/// <summary>What happens on its own when the scraper finds new jobs. Changed in the web UI; kept in the database.</summary>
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

    /// <summary>The jobs these settings notify about (still posted, with the title match chosen and every other condition).</summary>
    public JobFilter ToJobFilter() => Filter.ToJobFilter() with { Matches = EveryNewJob ? [] : Matches, Posting = "open" };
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

    public JobFilter ToJobFilter() => new()
    {
        Title = Title, TitleNot = TitleExclude, Company = Company, CompanyNot = CompanyExclude, Location = Location, LocationNot = LocationExclude,
        PostedWithin = PostedWithinDays, IncludeUndated = IncludeUndated, Starred = Starred, MinResumeFit = MinResumeFit, MinContextFit = MinContextFit,
    };

    /// <summary>No conditions set.</summary>
    [JsonIgnore]
    public bool IsEmpty => this == new NotifyFilter();

    private static string Clean(string? s) => string.Join(", ", TextCriteria.Alternatives(s));
}

/// <summary>Raised by the scraper and the AI runs, so automation can react without polling.</summary>
public sealed class JobEvents
{
    /// <summary>The scraper recorded new jobs.</summary>
    public event Action? JobsAdded;

    /// <summary>AI results (title matches, analyses) were written into the jobs table.</summary>
    public event Action? ResultsWritten;

    public void OnJobsAdded() => JobsAdded?.Invoke();

    public void OnResultsWritten() => ResultsWritten?.Invoke();
}

/// <summary>A setting the UI sent can't be saved; the message says why.</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>Loads and saves <see cref="AutomationSettings"/> in the database (settings and automations tables).</summary>
public sealed class AutomationStore
{
    public static readonly string[] MatchValues = ["High", "Medium", "Low", "None"];
    public static readonly string[] Services = ["homeassistant", "ntfy", "pushcut", "pushover", "ifttt", "webhook"];
    public const string PushoverApi = "https://api.pushover.net/1/messages.json";
    public const string AutoScreenKey = "auto_screen";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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

    private readonly JobDb _db;
    private readonly Lock _lock = new();
    private AutomationSettings _current;
    private long _automationId;

    public AutomationStore(JobDb db)
    {
        _db = db;
        (_current, _automationId) = Load();
    }

    /// <summary>The automation the settings' webhook is (the first one).</summary>
    public long AutomationId
    {
        get { lock (_lock) return _automationId; }
    }

    public AutomationSettings Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Raised after settings are saved.</summary>
    public event Action<AutomationSettings>? Changed;

    private (AutomationSettings, long) Load()
    {
        using var c = _db.Open();
        var autoScreen = JobDb.Scalar(c, "SELECT value FROM settings WHERE key = $k", null, ("$k", AutoScreenKey)) as string == "true";
        using var cmd = JobDb.Command(c, "SELECT id, settings, enabled, since_utc FROM automations ORDER BY position, id LIMIT 1");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (new AutomationSettings { AutoScreen = autoScreen }, 0);
        var w = JsonSerializer.Deserialize<WebhookSettings>(r.GetString(1), Json) ?? new WebhookSettings();
        w = w with { Enabled = r.GetInt64(2) == 1, SinceUtc = JobDb.ParseStamp(JobDb.Str(r, 3)) };
        return (new AutomationSettings { AutoScreen = autoScreen, Webhook = w }, r.GetInt64(0));
    }

    /// <summary>Adds an automation and returns its id.</summary>
    public static long Insert(SqliteConnection c, SqliteTransaction? tx, string name, WebhookSettings w, int position)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        JobDb.Exec(c, """
            INSERT INTO automations(name, enabled, settings, since_utc, position, created_utc, updated_utc) VALUES($n, $e, $s, $since, $p, $now, $now)
            """, tx, ("$n", name), ("$e", w.Enabled ? 1 : 0), ("$s", JsonSerializer.Serialize(w with { SinceUtc = null }, Json)),
            ("$since", w.SinceUtc is { } since ? JobDb.Stamp(since) : null), ("$p", position), ("$now", now));
        return JobDb.Count(c, "SELECT last_insert_rowid()", tx);
    }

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

            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            JobDb.SetSetting(c, tx, AutoScreenKey, saved.AutoScreen ? "true" : "false");
            if (_automationId == 0) _automationId = Insert(c, tx, "Home Assistant", saved.Webhook, position: 1);
            else
                JobDb.Exec(c, "UPDATE automations SET enabled = $e, settings = $s, since_utc = $since, updated_utc = $now WHERE id = $id", tx,
                    ("$e", saved.Webhook.Enabled ? 1 : 0), ("$s", JsonSerializer.Serialize(saved.Webhook with { SinceUtc = null }, Json)),
                    ("$since", since is { } t ? JobDb.Stamp(t) : null), ("$now", JobDb.Stamp(DateTime.UtcNow)), ("$id", _automationId));
            tx.Commit();
            _current = saved;
        }
        Changed?.Invoke(saved);
        return saved;
    }
}
