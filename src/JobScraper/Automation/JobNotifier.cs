using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Data.Sqlite;

namespace JobScraper.Automation;

/// <summary>A job as the notifications send it.</summary>
public sealed record NotifyJob(string Title, string Company, string Location, string Url, string TitleMatch, string TitleReason,
    string Site, string DaysSincePosted, string FirstSeenUtc);

/// <summary>A sent (or failed) notification, for the web UI; sent ones are kept in the database (notifications_sent).</summary>
public sealed record NotificationRecord(DateTime At, string Key, string Title, string Company, string Match, bool Ok, string? Error);

/// <summary>Sends notifications for one automation through its service (see <see cref="JobNotifier.BuildRequest"/>).</summary>
public interface INotificationSender
{
    /// <summary>Whether this sender handles the service (e.g. "hass").</summary>
    bool Handles(string service);

    Task<(bool Ok, string? Error)> SendAsync(JobAutomation a, JobNotifier.NotifyMessage m, CancellationToken ct);
}

/// <summary>
/// Sends notifications about new jobs for every enabled automation: the jobs found since the automation's start time that meet
/// its conditions (with a title match chosen, once the title is screened). Each automation sends a job once; what was sent is
/// recorded in the database, so a restart doesn't repeat anything. The same job may be sent by several automations.
/// </summary>
public sealed class JobNotifier(
    AutomationStore store,
    JobEvents events,
    JobDb db,
    IHttpClientFactory httpFactory,
    IEnumerable<INotificationSender> senders,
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

    /// <summary>Delivery state of one automation (failures back off: 1, 5, 15, then 60 minutes).</summary>
    private sealed class State
    {
        public int Failures;
        public DateTime? RetryAfterUtc, LastErrorUtc;
        public string? LastError;
        public readonly List<NotificationRecord> Failed = [];
    }

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<long, State> _state = [];

    private State StateOf(long id)
    {
        lock (_lock)
        {
            if (!_state.TryGetValue(id, out var s)) _state[id] = s = new State();
            return s;
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        events.JobsAdded += Wake;
        events.ResultsWritten += Wake;
        store.Changed += () =>
        {
            lock (_lock)
                foreach (var s in _state.Values)
                {
                    s.RetryAfterUtc = null; // e.g. a corrected URL: try again right away
                    s.Failures = 0;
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
                foreach (var a in store.All.Where(a => a.Enabled))
                {
                    try
                    {
                        await CheckAsync(a, stoppingToken);
                    }
                    catch (SqliteException ex)
                    {
                        logger.LogWarning("Notifications ({Automation}): couldn't read the database: {Error}", a.Name, ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckAsync(JobAutomation a, CancellationToken ct)
    {
        if (AutomationStore.Problem(a) is not null || a.SinceUtc is not { } since) return;
        var s = StateOf(a.Id);
        lock (_lock)
            if (s.RetryAfterUtc is { } retry && DateTime.UtcNow < retry) return;

        var jobs = Pending(a, since);
        if (jobs.Count > 0) await SendAsync(a, jobs, ct);
    }

    private static NotifyJob ReadJob(SqliteDataReader r) => new(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9));

    /// <summary>Jobs first seen since <paramref name="since"/> that meet the conditions and weren't sent yet, best matches first.</summary>
    private List<(string Key, NotifyJob Job)> Pending(JobAutomation a, DateTime since)
    {
        var args = new List<(string, object?)> { ("$since", JobDb.Stamp(since)), ("$a", a.Id) };
        var where = JobSql.Where(a.ToJobFilter(), args, DateTime.UtcNow);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, $"""
            SELECT {JobColumnsSql} FROM jobs j
            WHERE first_seen_utc >= $since AND {where}
              AND NOT EXISTS (SELECT 1 FROM notifications_sent n WHERE n.automation_id = $a AND n.job_key = j.job_key)
            ORDER BY {JobSql.MatchRank} DESC, first_seen_utc DESC, id DESC
            """, null, [.. args]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, NotifyJob)>();
        while (r.Read()) list.Add((r.GetString(0), ReadJob(r)));
        return [.. list.DistinctBy(j => j.Item1)];
    }

    /// <summary>
    /// What an automation (saved or not) would have sent for the jobs found in the last <paramref name="days"/> days (whether
    /// or not they were sent): how many match, a few examples, and how many meet the other conditions but wait for title screening.
    /// </summary>
    public object Preview(JobAutomation a, int days)
    {
        a = AutomationStore.Normalize(a);
        var now = DateTime.UtcNow;
        var since = JobDb.Stamp(now.AddDays(-days));
        using var c = db.Open();
        var found = JobDb.Count(c, "SELECT count(*) FROM jobs WHERE first_seen_utc >= $s", null, ("$s", since));

        var args = new List<(string, object?)> { ("$s", since) };
        var where = JobSql.Where(a.ToJobFilter(), args, now);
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
        if (!a.EveryNewJob)
        {
            var wargs = new List<(string, object?)> { ("$s", since) };
            var other = JobSql.Where(a.ToJobFilter() with { Matches = [] }, wargs, now);
            waiting = JobDb.Count(c, $"SELECT count(*) FROM jobs WHERE first_seen_utc >= $s AND ifnull(title_match, '') = '' AND {other}", null, [.. wargs]);
        }
        return new { days, found, matched, waiting, sample };
    }

    private async Task SendAsync(JobAutomation a, List<(string Key, NotifyJob Job)> jobs, CancellationToken ct)
    {
        List<List<(string Key, NotifyJob Job)>> batches = a.Summary || jobs.Count > MaxSingle
            ? [jobs]
            : [.. jobs.Select(j => new List<(string Key, NotifyJob Job)> { j })];
        var s = StateOf(a.Id);
        foreach (var batch in batches)
        {
            var message = Compose(a, batch.Count == 1 ? "new_job" : "new_jobs", [.. batch.Select(b => b.Job)]);
            var (ok, error) = await DeliverAsync(a, message, ct);
            var now = DateTime.UtcNow;
            var records = batch.Select(b => new NotificationRecord(now, b.Key, b.Job.Title, b.Job.Company, b.Job.TitleMatch, ok, error)).ToList();
            lock (_lock)
            {
                if (ok)
                {
                    s.Failures = 0;
                    s.RetryAfterUtc = null;
                }
                else
                {
                    s.Failures++;
                    s.LastError = error;
                    s.LastErrorUtc = now;
                    // 1, 5, 15, then 60 minutes between attempts while the service keeps failing.
                    s.RetryAfterUtc = now.AddMinutes(s.Failures switch { 1 => 1, 2 => 5, 3 => 15, _ => 60 });
                    s.Failed.AddRange(records);
                    if (s.Failed.Count > 20) s.Failed.RemoveRange(0, s.Failed.Count - 20);
                }
            }
            if (!ok)
            {
                logger.LogWarning("{Automation}: sending {Count} job(s) failed: {Error}", a.Name, batch.Count, error);
                return;
            }
            RecordSent(a.Id, records);
            logger.LogInformation("{Automation}: sent {Count} job(s), first: {Title}", a.Name, batch.Count, batch[0].Job.Title);
        }
    }

    /// <summary>
    /// A notification: the automation's name, the job line (e.g. "High match: Senior IT Architect" or "5 new job matches"),
    /// the details (company, location, reason; or the jobs in brief), the link, and the jobs it's about (best match first).
    /// </summary>
    public sealed record NotifyMessage(string Event, string Automation, long AutomationId, string Title, string Message, string Url, IReadOnlyList<NotifyJob> Jobs)
    {
        /// <summary>
        /// What Home Assistant and plain webhooks receive. <c>title</c>, <c>message</c> and <c>url</c> are ready to use in a
        /// phone notification; <c>automation</c> is the automation's name; <c>job</c> is the best match and <c>jobs</c> all of them.
        /// </summary>
        public object Json => new
        {
            @event = Event, title = Title, message = Message, url = Url, count = Jobs.Count, automation = Automation, automationId = AutomationId,
            job = Jobs[0], jobs = Jobs,
        };

        /// <summary>The job line, then the details: the text of services whose notification title is the automation's name.</summary>
        public string Body => Message.Length > 0 ? $"{Title}\n{Message}" : Title;
    }

    public static NotifyMessage Compose(JobAutomation a, string evt, IReadOnlyList<NotifyJob> jobs)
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
        var name = a.Name.Length > 0 ? a.Name : "JobScraper";
        return new NotifyMessage(evt, name, a.Id, title, message, first.Url, jobs);
    }

    /// <summary>
    /// The request each service expects. Home Assistant and plain webhooks get <see cref="NotifyMessage.Json"/>; ntfy, Pushcut
    /// and Pushover show the automation's name as the title and the job line first in the text; IFTTT gets value1 = the
    /// automation's name, value2 = the job line and details, value3 = the link.
    /// </summary>
    public static HttpRequestMessage BuildRequest(JobAutomation a, NotifyMessage m)
    {
        static HttpRequestMessage PostJson(string url, object body) =>
            new(HttpMethod.Post, url) { Content = JsonContent.Create(body, body.GetType(), options: Json) };
        static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

        switch (a.Service)
        {
            case "ntfy":
            {
                // ntfy takes JSON at the server's root, with the topic inside (https://ntfy.sh/topic → https://ntfy.sh/ + "topic").
                var uri = new Uri(a.Url);
                var path = uri.AbsolutePath.TrimEnd('/');
                var cut = path.LastIndexOf('/');
                var request = PostJson($"{uri.GetLeftPart(UriPartial.Authority)}{path[..cut]}/", new
                {
                    topic = Uri.UnescapeDataString(path[(cut + 1)..]), title = Cut(m.Automation, 250), message = Cut(m.Body, 4000),
                    click = m.Url, tags = new[] { "briefcase" },
                });
                if (a.Token.Length > 0) request.Headers.Authorization = new("Bearer", a.Token);
                return request;
            }
            case "pushcut":
                return PostJson(a.Url, new { title = m.Automation, text = m.Body, defaultAction = new { url = m.Url } });
            case "pushover":
            {
                var form = new Dictionary<string, string>
                {
                    ["token"] = a.Token, ["user"] = a.UserKey, ["title"] = Cut(m.Automation, 250), ["message"] = Cut(m.Body, 1024),
                };
                if (m.Url.Length > 0)
                {
                    form["url"] = Cut(m.Url, 512);
                    form["url_title"] = "Open the posting";
                }
                return new HttpRequestMessage(HttpMethod.Post, AutomationStore.PushoverApi) { Content = new FormUrlEncodedContent(form) };
            }
            case "ifttt":
                return PostJson(a.Url, new { value1 = m.Automation, value2 = m.Body, value3 = m.Url });
            default:
                return PostJson(a.Url, m.Json);
        }
    }

    private async Task<(bool Ok, string? Error)> DeliverAsync(JobAutomation a, NotifyMessage m, CancellationToken ct)
    {
        if (senders.FirstOrDefault(s => s.Handles(a.Service)) is { } sender) return await sender.SendAsync(a, m, ct);
        try
        {
            using var request = BuildRequest(a, m);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = (await JobScraper.Scraping.HttpText.ReadAsync(response.Content, ct)).ReplaceLineEndings(" ").Trim();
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

    /// <summary>Sends a sample notification (the newest High match, if any) for an automation, saved or not.</summary>
    public async Task<(bool Ok, string Message)> SendTestAsync(JobAutomation automation, CancellationToken ct)
    {
        var a = AutomationStore.Normalize(automation);
        if (AutomationStore.Problem(a) is { } problem) return (false, problem);
        NotifyJob? sample = null;
        try
        {
            using var c = db.Open();
            using var cmd = JobDb.Command(c, $"SELECT {JobColumnsSql} FROM jobs WHERE title_match = 'High' ORDER BY first_seen_utc DESC, id DESC LIMIT 1");
            using var r = cmd.ExecuteReader();
            if (r.Read()) sample = ReadJob(r);
        }
        catch (SqliteException)
        {
            // a sample job is a nicety; the placeholder below will do
        }
        sample ??= new NotifyJob("Example job title", "Example company", "Remote", "https://example.com/jobs/123", "High",
            "An example of the reason for the match", "Example", "1", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var (ok, error) = await DeliverAsync(a, Compose(a, "test", [sample]), ct);
        if (!ok) return (false, error ?? "Sending failed.");
        return (true, a.Service switch
        {
            "homeassistant" => "Sent. Home Assistant answers OK even when no automation uses the webhook ID, so check that the " +
                               "automation ran (its trace) or that your phone got the notification.",
            "ifttt" => "Sent, and IFTTT accepted it. If nothing arrives, check the event name in the URL and the applet's activity.",
            "webhook" => "Sent; the address answered OK.",
            _ => "Sent. Check your phone.",
        });
    }

    /// <summary>How each automation is doing: jobs sent, the last one, and whether sending is failing.</summary>
    public Dictionary<long, object> Status()
    {
        var sent = new Dictionary<long, (long Count, string? Last)>();
        try
        {
            using var c = db.Open();
            using var cmd = JobDb.Command(c, "SELECT automation_id, count(*), max(sent_utc) FROM notifications_sent GROUP BY automation_id");
            using var r = cmd.ExecuteReader();
            while (r.Read()) sent[r.GetInt64(0)] = (r.GetInt64(1), JobDb.Str(r, 2));
        }
        catch (SqliteException)
        {
            // shown as nothing sent
        }
        var result = new Dictionary<long, object>();
        foreach (var a in store.All)
        {
            var s = StateOf(a.Id);
            var (count, last) = sent.GetValueOrDefault(a.Id);
            lock (_lock)
                result[a.Id] = new
                {
                    sentTotal = count, lastSentUtc = JobDb.ParseStamp(last), lastError = s.LastError, lastErrorUtc = s.LastErrorUtc,
                    retryAfterUtc = s.RetryAfterUtc, failing = s.Failures > 0,
                };
        }
        return result;
    }

    /// <summary>What an automation sent (newest first), with recent failures.</summary>
    public List<NotificationRecord> History(long automation, int limit = 50)
    {
        var list = new List<NotificationRecord>();
        using (var c = db.Open())
        using (var cmd = JobDb.Command(c, """
                   SELECT sent_utc, job_key, ifnull(title, ''), ifnull(company, ''), ifnull(match, '') FROM notifications_sent
                   WHERE automation_id = $a ORDER BY sent_utc DESC LIMIT $n
                   """, null, ("$a", automation), ("$n", limit)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                list.Add(new NotificationRecord(JobDb.ParseStamp(r.GetString(0)) ?? DateTime.MinValue, r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), true, null));
        var s = StateOf(automation);
        lock (_lock) list.AddRange(s.Failed);
        return [.. list.OrderByDescending(x => x.At).Take(limit)];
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
}
