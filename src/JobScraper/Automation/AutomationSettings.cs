using System.Text.Json;
using System.Text.Json.Serialization;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Automation;

/// <summary>
/// One named automation: which new jobs (<see cref="Criteria"/>, found from <see cref="SinceUtc"/> on) are sent where
/// (<see cref="Service"/> and its address), one notification per job or one summary. Several automations may send the same job.
/// </summary>
public sealed record JobAutomation
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }

    /// <summary>homeassistant, ntfy, pushcut, pushover, ifttt, webhook or hass (this Home Assistant, in the HA app).</summary>
    public string Service { get; init; } = "homeassistant";

    /// <summary>
    /// The address to POST to: a Home Assistant webhook (http://HOST:8123/api/webhook/ID), an ntfy topic
    /// (https://ntfy.sh/TOPIC), a Pushcut notification's webhook, an IFTTT Webhooks trigger, or any URL. Not used for
    /// Pushover and hass. These addresses contain secrets.
    /// </summary>
    public string Url { get; init; } = "";

    /// <summary>ntfy: an access token for a protected topic (optional). Pushover: the application's API token.</summary>
    public string Token { get; init; } = "";

    /// <summary>Pushover: your user key.</summary>
    public string UserKey { get; init; } = "";

    /// <summary>hass: the notify action to call, e.g. notify.mobile_app_pixel.</summary>
    public string NotifyAction { get; init; } = "";

    /// <summary>Which jobs. No title match levels means every new job, as soon as it's found. Removed jobs are never sent.</summary>
    public JobFilter Criteria { get; init; } = new() { Matches = ["High", "Medium"] };

    /// <summary>One call per batch of jobs, instead of one per job.</summary>
    public bool Summary { get; init; }

    /// <summary>Only jobs first seen from this time on are sent. Set when the automation is turned on or its conditions change.</summary>
    public DateTime? SinceUtc { get; init; }

    /// <summary>
    /// The saved view the conditions come from. With <see cref="FollowView"/> the automation uses the view's filters and
    /// follows it: saving the view changes the automation. Otherwise the view is only where a copy was loaded from.
    /// </summary>
    public long? ViewId { get; init; }

    /// <summary>Use the saved view <see cref="ViewId"/> as the conditions, kept in step with it.</summary>
    public bool FollowView { get; init; }

    public int Position { get; init; }

    [JsonIgnore]
    public bool EveryNewJob => Criteria.Normalized().Matches.Length is 0 or 5;

    /// <summary>The jobs this automation sends: its conditions, still posted.</summary>
    public JobFilter ToJobFilter() => Criteria.Normalized() with { Posting = "open", FoundWithin = null };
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

/// <summary>The automations and the automatic-screening switch, in the database (automations and settings tables).</summary>
public sealed class AutomationStore
{
    public static readonly string[] MatchValues = ["High", "Medium", "Low", "None"];
    public static readonly string[] Services = ["homeassistant", "ntfy", "pushcut", "pushover", "ifttt", "webhook", "hass"];
    public const string PushoverApi = "https://api.pushover.net/1/messages.json";
    public const string AutoScreenKey = "auto_screen";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly JobDb _db;
    private readonly SavedViews _views;
    private readonly Lock _lock = new();
    private List<JobAutomation> _all;
    private bool _autoScreen;

    public AutomationStore(JobDb db, SavedViews views)
    {
        _db = db;
        _views = views;
        _all = Load();
        _autoScreen = db.GetSetting(AutoScreenKey) == "true";
        views.Changed += FollowViews;
        FollowViews(); // a view changed by an older version, or while this wasn't running
    }

    /// <summary>Screen the titles of new jobs automatically (one switch for everything).</summary>
    public bool AutoScreen
    {
        get { lock (_lock) return _autoScreen; }
    }

    public IReadOnlyList<JobAutomation> All
    {
        get { lock (_lock) return _all; }
    }

    public JobAutomation? Get(long id) => All.FirstOrDefault(a => a.Id == id);

    /// <summary>Raised after an automation is added, changed or deleted.</summary>
    public event Action? Changed;

    /// <summary>Raised when automatic screening is turned on or off.</summary>
    public event Action<bool>? AutoScreenChanged;

    public void SetAutoScreen(bool on)
    {
        _db.SetSetting(AutoScreenKey, on ? "true" : "false");
        lock (_lock) _autoScreen = on;
        AutoScreenChanged?.Invoke(on);
    }

    // ---------- saved views ----------

    /// <summary>
    /// An automation that follows a saved view, with the view's filters as its conditions (title match levels included).
    /// Throws <see cref="SettingsException"/> when the view no longer exists.
    /// </summary>
    public JobAutomation Resolve(JobAutomation a)
    {
        if (!a.FollowView) return a;
        var view = (a.ViewId is { } id ? _views.Get(id) : null) ?? throw new SettingsException("That saved view no longer exists; pick another.");
        return a with { Criteria = view.Filter };
    }

    /// <summary>
    /// Brings the automations that follow a view up to date with it. A changed view counts as changed conditions: an
    /// automation that's on starts again from now, so widening the view doesn't send every older job it now includes. When
    /// the view was deleted, the automation keeps its last conditions as its own.
    /// </summary>
    private void FollowViews()
    {
        foreach (var a in All.Where(x => x.FollowView))
        {
            try
            {
                var view = a.ViewId is { } id ? _views.Get(id) : null;
                if (view is null) Save(a with { FollowView = false });
                else if (!Normalize(a with { Criteria = view.Filter }).Criteria.SameAs(a.Criteria)) Save(a);
            }
            catch (SettingsException)
            {
                // Its own settings can't be saved as they are (e.g. a destination that's no longer valid): leave it as it was.
            }
        }
    }

    // ---------- validation ----------

    /// <summary>Trims the fields and fills in what the service implies (e.g. Pushover's fixed address).</summary>
    public static JobAutomation Normalize(JobAutomation a)
    {
        var service = Services.Contains(a.Service ?? "") ? a.Service! : "homeassistant";
        var url = service switch { "pushover" => PushoverApi, "hass" => "", _ => (a.Url ?? "").Trim() };
        var criteria = (a.Criteria ?? new JobFilter()).Normalized();
        if (criteria.Matches.Length == JobFilter.MatchLevels.Length) criteria = criteria with { Matches = [] };
        return a with
        {
            Name = (a.Name ?? "").Trim(), Service = service, Url = url, Token = (a.Token ?? "").Trim(), UserKey = (a.UserKey ?? "").Trim(),
            NotifyAction = (a.NotifyAction ?? "").Trim(), Criteria = criteria with { Posting = "", FoundWithin = null },
        };
    }

    /// <summary>What's missing or wrong for sending with these settings, or null.</summary>
    public static string? Problem(JobAutomation a)
    {
        switch (a.Service)
        {
            case "pushover":
                return a.UserKey.Length == 0 || a.Token.Length == 0 ? "Enter your Pushover user key and an application's API token." : null;
            case "hass":
                return a.NotifyAction.StartsWith("notify.", StringComparison.Ordinal) ? null : "Pick the notify action to use first.";
        }
        if (a.Url.Length == 0)
            return a.Service switch
            {
                "homeassistant" => "Paste the webhook URL from Home Assistant first.",
                "ntfy" => "Enter the ntfy topic URL first, like https://ntfy.sh/your-topic.",
                "pushcut" => "Paste the webhook URL of your Pushcut notification first.",
                "ifttt" => "Paste your IFTTT webhook URL first.",
                _ => "Enter the URL to send to first.",
            };
        if (!(Uri.TryCreate(a.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            return "The URL must start with http:// or https://.";
        if (a.Service == "ntfy" && uri.AbsolutePath.Trim('/').Length == 0)
            return "Add the topic to the URL, like https://ntfy.sh/your-topic.";
        return null;
    }

    // ---------- changes ----------

    /// <summary>
    /// Adds (Id 0) or updates an automation. Throws <see cref="SettingsException"/> with a message for the UI. When an
    /// automation is turned on or its conditions change, it starts with jobs found from now on (so turning it on doesn't
    /// announce every job already in the list), unless a start time was chosen with the change.
    /// </summary>
    public JobAutomation Save(JobAutomation next)
    {
        var a = Normalize(Resolve(next));
        if (a.Name.Length == 0) throw new SettingsException("Give the automation a name; it's shown in every notification.");
        if (a.Name.Length > 60) throw new SettingsException("Keep the name under 60 characters.");
        var destinationGiven = a.Service is "pushover" or "hass" ? a.Enabled : a.Url.Length > 0;
        if ((a.Enabled || destinationGiven) && Problem(a) is { } problem && (a.Enabled || !problem.EndsWith("first.")))
            throw new SettingsException(problem);
        if (All.Any(x => x.Id != a.Id && x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))
            throw new SettingsException($"There's already an automation named \"{a.Name}\".");

        JobAutomation saved;
        lock (_lock)
        {
            var old = a.Id == 0 ? null : _all.FirstOrDefault(x => x.Id == a.Id) ?? throw new SettingsException("That automation no longer exists.");
            var criteriaChanged = old is null || !old.Criteria.SameAs(a.Criteria);
            var startChosen = a.SinceUtc is not null && a.SinceUtc != old?.SinceUtc;
            var since = startChosen ? a.SinceUtc
                : a.Enabled && (old is null || !old.Enabled || criteriaChanged || old.SinceUtc is null) ? DateTime.UtcNow
                : old?.SinceUtc;
            saved = a with { SinceUtc = since };

            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            if (old is null)
            {
                var position = (int)JobDb.Count(c, "SELECT ifnull(max(position), 0) + 1 FROM automations", tx);
                saved = saved with { Id = Insert(c, tx, saved with { Position = position }), Position = position };
            }
            else
            {
                saved = saved with { Position = old.Position };
                JobDb.Exec(c, "UPDATE automations SET name = $n, enabled = $e, settings = $s, since_utc = $since, updated_utc = $now WHERE id = $id", tx,
                    ("$n", saved.Name), ("$e", saved.Enabled ? 1 : 0), ("$s", SettingsJson(saved)), ("$since", Stamp(saved.SinceUtc)),
                    ("$now", JobDb.Stamp(DateTime.UtcNow)), ("$id", saved.Id));
            }
            tx.Commit();
            _all = Load();
            saved = _all.First(x => x.Id == saved.Id); // as stored (times to the second)
        }
        Changed?.Invoke();
        return saved;
    }

    /// <summary>A copy, turned off, named "… (copy)".</summary>
    public JobAutomation Duplicate(long id)
    {
        var a = Get(id) ?? throw new SettingsException("That automation no longer exists.");
        var name = $"{a.Name} (copy)";
        for (var n = 2; All.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); n++) name = $"{a.Name} (copy {n})";
        if (name.Length > 60) name = name[^60..];
        return Save(a with { Id = 0, Name = name, Enabled = false, SinceUtc = null });
    }

    public bool Delete(long id)
    {
        int deleted;
        lock (_lock)
        {
            using var c = _db.Open();
            deleted = JobDb.Exec(c, "DELETE FROM automations WHERE id = $id", null, ("$id", id)); // its sent history goes with it
            _all = Load();
        }
        if (deleted > 0) Changed?.Invoke();
        return deleted > 0;
    }

    public JobAutomation SetEnabled(long id, bool on)
    {
        var a = Get(id) ?? throw new SettingsException("That automation no longer exists.");
        return Save(a with { Enabled = on, SinceUtc = on && !a.Enabled ? null : a.SinceUtc });
    }

    // ---------- storage ----------

    private List<JobAutomation> Load()
    {
        using var c = _db.Open();
        using var cmd = JobDb.Command(c, "SELECT id, name, enabled, settings, since_utc, position FROM automations ORDER BY position, id");
        using var r = cmd.ExecuteReader();
        var list = new List<JobAutomation>();
        while (r.Read())
        {
            var a = Parse(r.GetString(3));
            list.Add(a with
            {
                Id = r.GetInt64(0), Name = r.GetString(1), Enabled = r.GetInt64(2) == 1, SinceUtc = JobDb.ParseStamp(JobDb.Str(r, 4)),
                Position = r.GetInt32(5),
            });
        }
        return list;
    }

    /// <summary>Reads an automation's settings; settings saved by the first database version (one webhook) are converted.</summary>
    private static JobAutomation Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("criteria", out _)) return JsonSerializer.Deserialize<JobAutomation>(json, Json) ?? new JobAutomation();
        var w = JsonSerializer.Deserialize<WebhookSettings>(json, Json) ?? new WebhookSettings();
        return FromWebhook(w);
    }

    /// <summary>The single webhook of earlier versions as an automation.</summary>
    public static JobAutomation FromWebhook(WebhookSettings w) => new()
    {
        Enabled = w.Enabled, Service = w.Service, Url = w.Url, Token = w.Token, UserKey = w.UserKey, Summary = w.Summary, SinceUtc = w.SinceUtc,
        Criteria = (w.Filter ?? new NotifyFilter()).ToJobFilter() with { Matches = w.EveryNewJob ? [] : w.Matches ?? [] },
    };

    private static string SettingsJson(JobAutomation a) =>
        JsonSerializer.Serialize(a with { Id = 0, Name = "", Enabled = false, SinceUtc = null, Position = 0 }, Json);

    private static string? Stamp(DateTime? t) => t is { } v ? JobDb.Stamp(v) : null;

    /// <summary>Adds an automation and returns its id.</summary>
    public static long Insert(SqliteConnection c, SqliteTransaction? tx, JobAutomation a)
    {
        var now = JobDb.Stamp(DateTime.UtcNow);
        JobDb.Exec(c, """
            INSERT INTO automations(name, enabled, settings, since_utc, position, created_utc, updated_utc) VALUES($n, $e, $s, $since, $p, $now, $now)
            """, tx, ("$n", a.Name), ("$e", a.Enabled ? 1 : 0), ("$s", SettingsJson(a)), ("$since", Stamp(a.SinceUtc)), ("$p", a.Position), ("$now", now));
        return JobDb.Count(c, "SELECT last_insert_rowid()", tx);
    }
}

// ---------- the settings.json of earlier versions (read by the one-time import) ----------

/// <summary>output/settings.json before the database: automatic screening and one webhook.</summary>
public sealed record AutomationSettings
{
    public bool AutoScreen { get; init; }
    public WebhookSettings Webhook { get; init; } = new();
}

/// <summary>The single notification destination and its conditions, before automations had names.</summary>
public sealed record WebhookSettings
{
    public bool Enabled { get; init; }
    public string Service { get; init; } = "homeassistant";
    public string Url { get; init; } = "";
    public string Token { get; init; } = "";
    public string UserKey { get; init; } = "";
    public bool EveryNewJob { get; init; }
    public string[] Matches { get; init; } = ["High", "Medium"];
    public NotifyFilter Filter { get; init; } = new();
    public bool Summary { get; init; }
    public DateTime? SinceUtc { get; init; }
}

/// <summary>The webhook's conditions on a job's columns, before the shared <see cref="JobFilter"/>.</summary>
public sealed record NotifyFilter
{
    public string Title { get; init; } = "";
    public string TitleExclude { get; init; } = "";
    public string Company { get; init; } = "";
    public string CompanyExclude { get; init; } = "";
    public string Location { get; init; } = "";
    public string LocationExclude { get; init; } = "";
    public int? PostedWithinDays { get; init; }
    public bool IncludeUndated { get; init; } = true;
    public string Starred { get; init; } = "";
    public int? MinResumeFit { get; init; }
    public int? MinContextFit { get; init; }

    public JobFilter ToJobFilter() => new()
    {
        Title = Title ?? "", TitleNot = TitleExclude ?? "", Company = Company ?? "", CompanyNot = CompanyExclude ?? "", Location = Location ?? "",
        LocationNot = LocationExclude ?? "", PostedWithin = PostedWithinDays, IncludeUndated = IncludeUndated, Starred = Starred ?? "",
        MinResumeFit = MinResumeFit, MinContextFit = MinContextFit,
    };
}
