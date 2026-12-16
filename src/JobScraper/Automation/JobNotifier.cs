using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Automation;

/// <summary>A job as the webhook sends it.</summary>
public sealed record NotifyJob(string Title, string Company, string Location, string Url, string TitleMatch, string TitleReason,
    string Site, string DaysSincePosted, string FirstSeenUtc);

/// <summary>A sent (or failed) notification, for the web UI; sent ones are kept in the database (notifications_sent).</summary>
public sealed record NotificationRecord(DateTime At, string Key, string Title, string Company, string Match, bool Ok, string? Error);

/// <summary>
/// Calls a webhook (a Home Assistant automation's webhook trigger) about new jobs that pass the filter in the web UI's
/// Automation panel: every new job, or new jobs whose TitleMatch is, say, High or Medium (sent once the title is screened).
/// Each job is sent once; jobs sent are recorded in the database so a restart doesn't send them again.
/// </summary>
public sealed class JobNotifier(
    AutomationStore store,
    JobEvents events,
    JobDb db,
    IHttpClientFactory httpFactory,
    ILogger<JobNotifier> logger) : BackgroundService
{
    public const string HttpClientName = "webhook";

    /// <summary>More jobs than this at once are sent as one summary, even in one-per-job mode.</summary>
    public const int MaxSingle = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, int> Rank = new(StringComparer.OrdinalIgnoreCase) { ["High"] = 4, ["Medium"] = 3, ["Low"] = 2, ["None"] = 1 };

    private const string JobColumnsSql =
        $"job_key, title, {JobSql.ShownCompany}, ifnull(location, ''), ifnull(url, ''), ifnull(title_match, ''), ifnull(title_reason, ''), site, " +
        "ifnull(days_since_posted, ''), first_seen_utc";

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _lock = new();
    private readonly List<NotificationRecord> _recent = [];
    private int _failures;
    private DateTime? _retryAfterUtc, _lastSentUtc, _lastErrorUtc;
    private string? _lastError;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        LoadRecent();
        events.JobsAdded += Wake;
        events.ResultsWritten += Wake;
        store.Changed += _ =>
        {
            lock (_lock)
            {
                _retryAfterUtc = null; // e.g. a corrected URL: try again right away
                _failures = 0;
            }
            Wake();
        };
        return base.StartAsync(cancellationToken);
    }

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // already woken
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Woken by new jobs or results; otherwise it looks every minute (catches runs from the command line).
                await _wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); // let a burst of changes settle
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (SqliteException ex)
                {
                    logger.LogWarning("Notifications: couldn't read the database: {Error}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var w = store.Current.Webhook;
        var automation = store.AutomationId;
        if (!w.Enabled || w.Url.Length == 0 || w.SinceUtc is not { } since || automation == 0) return;
        lock (_lock)
            if (_retryAfterUtc is { } retry && DateTime.UtcNow < retry) return;

        var jobs = Pending(automation, w, since);
        if (jobs.Count > 0) await SendAsync(automation, w, jobs, ct);
    }

    private static NotifyJob ReadJob(SqliteDataReader r, int o) => new(r.GetString(o + 1), r.GetString(o + 2), r.GetString(o + 3), r.GetString(o + 4),
        r.GetString(o + 5), r.GetString(o + 6), r.GetString(o + 7), r.GetString(o + 8), r.GetString(o + 9));

    /// <summary>Jobs first seen since <paramref name="since"/> that pass the filter and haven't been sent, best matches first.</summary>
    private List<(string Key, NotifyJob Job)> Pending(long automation, WebhookSettings w, DateTime since)
    {
        var args = new List<(string, object?)> { ("$since", JobDb.Stamp(since)), ("$a", automation) };
        var where = JobSql.Where(w.ToJobFilter(), args, DateTime.UtcNow);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, $"""
            SELECT {JobColumnsSql} FROM jobs j
            WHERE first_seen_utc >= $since AND {where}
              AND NOT EXISTS (SELECT 1 FROM notifications_sent n WHERE n.automation_id = $a AND n.job_key = j.job_key)
            ORDER BY {JobSql.MatchRank} DESC, first_seen_utc DESC, id DESC
            """, null, [.. args]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, NotifyJob)>();
        while (r.Read()) list.Add((r.GetString(0), ReadJob(r, 0)));
        return [.. list.DistinctBy(j => j.Item1)];
    }

    /// <summary>
    /// What these settings would have sent for the jobs found in the last <paramref name="days"/> days (whether or not they
    /// were sent): how many match, a few examples, and how many meet the other conditions but wait for title screening.
    /// </summary>
    public object Preview(WebhookSettings w, int days)
    {
        w = w with { Filter = (w.Filter ?? new NotifyFilter()).Normalized(), Matches = w.Matches ?? [] };
        var now = DateTime.UtcNow;
        var since = JobDb.Stamp(now.AddDays(-days));
        using var c = db.Open();
        var found = JobDb.Count(c, "SELECT count(*) FROM jobs WHERE first_seen_utc >= $s", null, ("$s", since));

        var args = new List<(string, object?)> { ("$s", since) };
        var where = JobSql.Where(w.ToJobFilter(), args, now);
        var matched = JobDb.Count(c, $"SELECT count(*) FROM jobs WHERE first_seen_utc >= $s AND {where}", null, [.. args]);
        var sample = new List<string>();
        using (var cmd = JobDb.Command(c, $"""
                   SELECT title_match, title, {JobSql.ShownCompany} FROM jobs WHERE first_seen_utc >= $s AND {where}
                   ORDER BY {JobSql.MatchRank} DESC, first_seen_utc DESC LIMIT 5
                   """, null, [.. args]))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                sample.Add((JobDb.Str(r, 0) is { Length: > 0 } m ? m + ": " : "") + $"{r.GetString(1)} ({r.GetString(2)})");

        long waiting = 0;
        if (!w.EveryNewJob)
        {
            var wargs = new List<(string, object?)> { ("$s", since) };
            var other = JobSql.Where(w.Filter.ToJobFilter(), wargs, now);
            waiting = JobDb.Count(c, $"SELECT count(*) FROM jobs WHERE first_seen_utc >= $s AND ifnull(title_match, '') = '' AND {other}", null, [.. wargs]);
        }
        return new { days, found, matched, waiting, sample };
    }

    private async Task<bool> SendAsync(long automation, WebhookSettings w, List<(string Key, NotifyJob Job)> jobs, CancellationToken ct)
    {
        List<List<(string Key, NotifyJob Job)>> batches = w.Summary || jobs.Count > MaxSingle
            ? [jobs]
            : [.. jobs.Select(j => new List<(string Key, NotifyJob Job)> { j })];
        foreach (var batch in batches)
        {
            var message = Compose(batch.Count == 1 ? "new_job" : "new_jobs", [.. batch.Select(b => b.Job)]);
            var (ok, error) = await DeliverAsync(w, message, ct);
            var now = DateTime.UtcNow;
            var records = batch.Select(b => new NotificationRecord(now, b.Key, b.Job.Title, b.Job.Company, b.Job.TitleMatch, ok, error)).ToList();
            lock (_lock)
            {
                _recent.AddRange(records);
                if (_recent.Count > 50) _recent.RemoveRange(0, _recent.Count - 50);
                if (ok)
                {
                    _lastSentUtc = now;
                    _failures = 0;
                    _retryAfterUtc = null;
                }
                else
                {
                    _failures++;
                    _lastError = error;
                    _lastErrorUtc = now;
                    // 1, 5, 15, then 60 minutes between attempts while the webhook keeps failing.
                    _retryAfterUtc = now.AddMinutes(_failures switch { 1 => 1, 2 => 5, 3 => 15, _ => 60 });
                }
            }
            if (!ok)
            {
                logger.LogWarning("Webhook call about {Count} job(s) failed: {Error}", batch.Count, error);
                return false;
            }
            RecordSent(automation, records);
            logger.LogInformation("Webhook: sent {Count} job(s), first: {Title}", batch.Count, batch[0].Job.Title);
        }
        return true;
    }

    /// <summary>A notification: its title, text and link, and the jobs it's about (best match first).</summary>
    public sealed record NotifyMessage(string Event, string Title, string Message, string Url, IReadOnlyList<NotifyJob> Jobs)
    {
        /// <summary>
        /// What Home Assistant and plain webhooks receive. <c>title</c>, <c>message</c> and <c>url</c> are ready to use in a
        /// phone notification; <c>job</c> is the best match and <c>jobs</c> all of them, with every field.
        /// </summary>
        public object Json => new { @event = Event, title = Title, message = Message, url = Url, count = Jobs.Count, job = Jobs[0], jobs = Jobs };
    }

    public static NotifyMessage Compose(string evt, IReadOnlyList<NotifyJob> jobs)
    {
        var first = jobs[0];
        string title, message;
        if (jobs.Count == 1)
        {
            title = first.TitleMatch.Length > 0 ? $"{first.TitleMatch} match: {first.Title}" : $"New job: {first.Title}";
            var where = string.Join(" · ", new[] { first.Company, first.Location }.Where(x => x.Length > 0));
            message = first.TitleReason.Length > 0 ? $"{where}\n{first.TitleReason}" : where;
        }
        else
        {
            var counts = jobs.GroupBy(j => j.TitleMatch.Length > 0 ? j.TitleMatch : "not screened")
                .OrderByDescending(g => Rank.GetValueOrDefault(g.Key)).Select(g => $"{g.Count()} {g.Key}");
            title = jobs.All(j => j.TitleMatch.Length > 0) ? $"{jobs.Count} new job matches" : $"{jobs.Count} new jobs";
            message = $"{string.Join(", ", counts)}: " + string.Join("; ", jobs.Take(5).Select(j => $"{j.Title} ({j.Company})")) +
                      (jobs.Count > 5 ? $"; and {jobs.Count - 5} more" : "");
        }
        return new NotifyMessage(evt, title, message, first.Url, jobs);
    }

    /// <summary>The request each service expects.</summary>
    private static HttpRequestMessage BuildRequest(WebhookSettings w, NotifyMessage m)
    {
        static HttpRequestMessage PostJson(string url, object body) =>
            new(HttpMethod.Post, url) { Content = JsonContent.Create(body, body.GetType(), options: Json) };
        static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

        switch (w.Service)
        {
            case "ntfy":
            {
                // ntfy takes JSON at the server's root, with the topic inside (https://ntfy.sh/topic → https://ntfy.sh/ + "topic").
                var uri = new Uri(w.Url);
                var path = uri.AbsolutePath.TrimEnd('/');
                var cut = path.LastIndexOf('/');
                var request = PostJson($"{uri.GetLeftPart(UriPartial.Authority)}{path[..cut]}/", new
                {
                    topic = Uri.UnescapeDataString(path[(cut + 1)..]), title = Cut(m.Title, 250), message = Cut(m.Message, 4000),
                    click = m.Url, tags = new[] { "briefcase" },
                });
                if (w.Token.Length > 0) request.Headers.Authorization = new("Bearer", w.Token);
                return request;
            }
            case "pushcut":
                return PostJson(w.Url, new { title = m.Title, text = m.Message, defaultAction = new { url = m.Url } });
            case "pushover":
            {
                var form = new Dictionary<string, string>
                {
                    ["token"] = w.Token, ["user"] = w.UserKey, ["title"] = Cut(m.Title, 250), ["message"] = Cut(m.Message, 1024),
                };
                if (m.Url.Length > 0)
                {
                    form["url"] = Cut(m.Url, 512);
                    form["url_title"] = "Open the posting";
                }
                return new HttpRequestMessage(HttpMethod.Post, AutomationStore.PushoverApi) { Content = new FormUrlEncodedContent(form) };
            }
            case "ifttt":
                return PostJson(w.Url, new { value1 = m.Title, value2 = m.Message, value3 = m.Url });
            default:
                return PostJson(w.Url, m.Json);
        }
    }

    private async Task<(bool Ok, string? Error)> DeliverAsync(WebhookSettings w, NotifyMessage m, CancellationToken ct)
    {
        try
        {
            using var request = BuildRequest(w, m);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = (await response.Content.ReadAsStringAsync(ct)).ReplaceLineEndings(" ").Trim();
            return (false, $"It answered {(int)response.StatusCode} {response.ReasonPhrase}." + (body.Length > 0 ? $" {body[..Math.Min(body.Length, 200)]}" : ""));
        }
        catch (HttpRequestException ex)
        {
            return (false, $"Couldn't reach it: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "No answer within 15 seconds.");
        }
    }

    /// <summary>Sends a sample notification (the newest High match, if any) with these settings, saved or not.</summary>
    public async Task<(bool Ok, string Message)> SendTestAsync(WebhookSettings settings, CancellationToken ct)
    {
        var w = AutomationStore.Normalize(settings);
        if (AutomationStore.Problem(w) is { } problem) return (false, problem);
        NotifyJob? sample = null;
        try
        {
            using var c = db.Open();
            using var cmd = JobDb.Command(c, $"SELECT {JobColumnsSql} FROM jobs WHERE title_match = 'High' ORDER BY first_seen_utc DESC, id DESC LIMIT 1");
            using var r = cmd.ExecuteReader();
            if (r.Read()) sample = ReadJob(r, 0);
        }
        catch (SqliteException)
        {
            // a sample job is a nicety; the placeholder below will do
        }
        sample ??= new NotifyJob("Example job title", "Example company", "Remote", "https://example.com/jobs/123", "High",
            "An example of the reason for the match", "Example", "1", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var (ok, error) = await DeliverAsync(w, Compose("test", [sample]), ct);
        if (!ok) return (false, error ?? "Sending failed.");
        return (true, w.Service switch
        {
            "homeassistant" => "Sent. Home Assistant answers OK even when no automation uses the webhook ID, so check that the " +
                               "automation ran (its trace) or that your phone got the notification.",
            "ifttt" => "Sent, and IFTTT accepted it. If nothing arrives, check the event name in the URL and the applet's activity.",
            "webhook" => "Sent; the address answered OK.",
            _ => "Sent. Check your phone.",
        });
    }

    public object Status()
    {
        long sentTotal;
        try
        {
            using var c = db.Open();
            sentTotal = JobDb.Count(c, "SELECT count(*) FROM notifications_sent WHERE automation_id = $a", null, ("$a", store.AutomationId));
        }
        catch (SqliteException)
        {
            sentTotal = 0;
        }
        lock (_lock)
        {
            return new
            {
                sentTotal, lastSentUtc = _lastSentUtc, lastError = _lastError, lastErrorUtc = _lastErrorUtc,
                retryAfterUtc = _retryAfterUtc, failing = _failures > 0,
                recent = _recent.AsEnumerable().Reverse().Take(15).ToList(),
            };
        }
    }

    /// <summary>The latest notifications sent, for the panel's history.</summary>
    private void LoadRecent()
    {
        try
        {
            using var c = db.Open();
            using var cmd = JobDb.Command(c, """
                SELECT sent_utc, job_key, ifnull(title, ''), ifnull(company, ''), ifnull(match, '') FROM notifications_sent
                WHERE automation_id = $a ORDER BY sent_utc DESC LIMIT 50
                """, null, ("$a", store.AutomationId));
            using var r = cmd.ExecuteReader();
            var rows = new List<NotificationRecord>();
            while (r.Read())
                rows.Add(new NotificationRecord(JobDb.ParseStamp(r.GetString(0)) ?? DateTime.MinValue, r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), true, null));
            rows.Reverse();
            lock (_lock)
            {
                _recent.AddRange(rows);
                _lastSentUtc = _recent.LastOrDefault()?.At;
            }
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Could not read the sent notifications: {Error}", ex.Message);
        }
    }

    private void RecordSent(long automation, IEnumerable<NotificationRecord> records)
    {
        try
        {
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            foreach (var r in records)
                JobDb.Exec(c, """
                    INSERT OR REPLACE INTO notifications_sent(automation_id, job_key, sent_utc, title, company, match) VALUES($a, $k, $t, $title, $co, $m)
                    """, tx, ("$a", automation), ("$k", r.Key), ("$t", JobDb.Stamp(r.At)), ("$title", r.Title), ("$co", r.Company), ("$m", r.Match));
            tx.Commit();
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Could not record sent notifications: {Error}", ex.Message);
        }
    }

    private static string FirstNonEmpty(string a, string b) => a.Length > 0 ? a : b;
}
