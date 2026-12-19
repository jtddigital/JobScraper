using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using JobScraper.Jobs;
using JobScraper.Templates;

namespace JobScraper.Scraping;

/// <summary>Runs one site template end to end: fetch (with paging), parse, filter, return postings.</summary>
public sealed class SiteScraper(IHttpClientFactory httpFactory, ILogger<SiteScraper> logger, JobScraper.Companies.AdzunaCredentials? adzuna = null)
{
    public const string HttpClientName = "scraper";

    public async Task<IReadOnlyList<JobPosting>> ScrapeAsync(SiteTemplate t, CancellationToken ct) => (await ScrapeFullAsync(t, ct)).Jobs;

    /// <summary>
    /// Scrapes a site. <see cref="ScrapeResult.Listed"/> is everything the site listed (before the template's filters), and
    /// <see cref="ScrapeResult.Complete"/> is false when a listing stopped at its page limit, so it may have had more jobs.
    /// </summary>
    /// <summary>
    /// For a listing read in one request: the version tag (ETag) the site gave last time, sent as If-None-Match, and what
    /// came back. A "not changed" answer (HTTP 304) is tiny and means there's nothing to do.
    /// </summary>
    public sealed class ListingVersion
    {
        public string? IfNoneMatch { get; init; }
        public string? ETag { get; set; }
        public bool NotModified { get; set; }
    }

    public static bool IsSingleRequest(SiteTemplate t) => t.Pagination is null && t.Request.Partitions is not { Count: > 1 } && t.Request.Body is null;

    public async Task<ScrapeResult> ScrapeFullAsync(SiteTemplate t, CancellationToken ct, Func<JobPosting, bool>? known = null, ListingVersion? version = null)
    {
        var parser = PageParsers.For(t);
        var http = httpFactory.CreateClient(HttpClientName);
        var results = new Dictionary<string, JobPosting>();
        var complete = true;

        // Partitions split one site into several listings (e.g. one per job function) for sites that stop paging after N pages.
        var partitions = t.Request.Partitions is { Count: > 0 } p ? p : [""];
        for (var n = 0; n < partitions.Count; n++)
        {
            if (n > 0 && t.Pagination?.DelayMs is > 0 and var d) await Task.Delay(d, ct);
            if (partitions.Count > 1) RunLog.Write($"Listing {n + 1} of {partitions.Count}: {partitions[n]}");
            complete &= await ScrapeListingAsync(t, parser, http, partitions[n], results, ct, known, IsSingleRequest(t) ? version : null);
        }
        if (version is { NotModified: true }) return new ScrapeResult([], [], true) { Unchanged = true };

        var listed = results.Values.ToList();
        var kept = listed.Where(j => PassesFilters(j, t.Filters)).ToList();
        RunLog.Write(kept.Count == listed.Count
            ? $"Listed {listed.Count} jobs{(complete ? "" : " (stopped at the page limit; there may be more)")}"
            : $"Listed {listed.Count} jobs, {kept.Count} kept by the site's filters{(complete ? "" : " (stopped at the page limit; there may be more)")}");
        return new ScrapeResult(kept, listed, complete);
    }

    /// <summary>Returns false when it stopped at the page limit rather than at the end of the listing.</summary>
    private async Task<bool> ScrapeListingAsync(SiteTemplate t, IPageParser parser, HttpClient http, string partition,
        Dictionary<string, JobPosting> results, CancellationToken ct, Func<JobPosting, bool>? known, ListingVersion? version = null)
    {
        var paging = t.Pagination;
        var pageSize = paging?.PageSize ?? 20;
        var page = paging?.StartPage ?? 1;
        var offset = 0;
        var maxPages = paging is null ? 1 : Math.Max(1, paging.MaxPages);
        var usesTokens = UsesPagingTokens(t);

        var seenInListing = new HashSet<string>();
        string? nextUrl = null;

        for (var i = 0; i < maxPages; i++)
        {
            var last = i == maxPages - 1;
            var url = nextUrl ?? Fill(t.Request.Url, page, offset, pageSize, partition);
            var body = t.Request.Body is null ? null : Fill(t.Request.Body.ToJsonString(), page, offset, pageSize, partition);
            var uri = new Uri(url);

            var content = await FetchAsync(http, t, uri, body, ct, version);
            if (version is { NotModified: true })
            {
                RunLog.Write("Not changed since the last check (the site answered 304): nothing to read");
                return true;
            }
            var parsed = parser.Parse(content, uri, t);

            var fresh = 0;
            var unknown = 0;
            foreach (var fields in parsed.Items)
            {
                var job = JobPosting.FromFields(t.Name, t.Company, fields);
                if (string.IsNullOrWhiteSpace(job.Title)) continue;
                if (seenInListing.Add(job.DedupeKey)) fresh++;
                if (known is not null && !known(job)) unknown++;
                results.TryAdd(job.DedupeKey, job);
            }

            logger.LogDebug("{Site} {Partition} page {Page}: {Count} items ({Fresh} new)", t.Name, partition, i + 1, parsed.Items.Count, fresh);
            RunLog.Write($"Page {i + 1}: {parsed.Items.Count} jobs" + (fresh < parsed.Items.Count ? $" ({fresh} not seen on earlier pages)" : "") +
                         (i == 0 && parsed.Total is > 0 and var tot ? $"; the site says {tot} in all" : ""));

            // Stop conditions: empty page, a page that repeats what we've seen (site ignores paging), or no way to page further.
            if (parsed.Items.Count == 0 || fresh == 0 || paging is null) return true;
            offset += parsed.Items.Count;
            page++;
            if (parsed.Total is > 0 and var total && offset >= total) return true; // some APIs (Workday) send total only on page 1

            // A short page is the last one: no request just to find an empty page.
            if (parsed.Items.Count < pageSize && parsed.Total is null && (paging.ShortPageEnds || AsksForPageSize(t))) return true;

            // A quick check of a newest-first listing: a page with nothing new means the rest is older, already known.
            if (known is not null && paging.NewestFirst && unknown == 0)
            {
                RunLog.Write($"Stopped after page {i + 1}: nothing on it is new (the listing shows the newest jobs first)");
                return false;
            }

            if (paging.NextSelector is not null)
            {
                if (parsed.NextUrl is null || parsed.NextUrl == url) return true;
                nextUrl = parsed.NextUrl;
            }
            else if (!usesTokens) return true;

            if (last)
            {
                RunLog.Write($"Stopped at the page limit ({maxPages} pages)");
                return false; // the page limit: there may be more jobs than were read
            }
            if (paging.DelayMs > 0) await Task.Delay(paging.DelayMs, ct);
        }
        return true;
    }

    /// <summary>
    /// Runs the template's <see cref="DetailSpec"/> lookup for each job that needs one and returns the jobs with the values it found.
    /// Call it only with jobs that are about to be recorded. Failed lookups leave a job as it was; after 5 failures in a row the
    /// remaining jobs are passed through unchanged (they keep the listing's values), so a broken detail URL cannot stall a poll.
    /// </summary>
    /// <summary>How many detail lookups a check may still make (<see cref="DetailSpec.MaxPerRun"/>).</summary>
    public sealed class DetailBudget(int left)
    {
        public int Left { get; set; } = left;
        public int Skipped { get; set; }
    }

    public async Task<IReadOnlyList<JobPosting>> EnrichAsync(SiteTemplate t, IReadOnlyList<JobPosting> jobs, CancellationToken ct, DetailBudget? budget = null)
    {
        if (t.Detail is not { } d || jobs.Count == 0) return jobs;

        var http = httpFactory.CreateClient(HttpClientName);
        var accept = d.Type == "json"
            ? t.Request.Headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            : [new KeyValuePair<string, string>("Accept", "text/html,application/xhtml+xml")];
        var result = new List<JobPosting>(jobs.Count);
        int looked = 0, failedInARow = 0, failed = 0;

        foreach (var job in jobs)
        {
            if (failedInARow >= 5 || !NeedsDetail(job, d))
            {
                result.Add(job);
                continue;
            }
            if (budget is not null && budget.Left <= 0)
            {
                budget.Skipped++;
                result.Add(job);
                continue;
            }
            if (budget is not null) budget.Left--;
            if (looked++ > 0 && d.DelayMs > 0) await Task.Delay(d.DelayMs, ct);
            try
            {
                var uri = new Uri(d.Url.Replace("${id}", job.Id ?? "").Replace("${url}", job.Url ?? ""));
                var content = await SendAsync(http, t.Name, HttpMethod.Get, uri, accept, null, null, ct, logSuccess: false);
                result.Add(job.WithValues(DetailParser.Parse(content, uri, d)));
                failedInARow = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug("{Site}: detail lookup failed for {Id}: {Error}", t.Name, job.Id ?? job.Url, ex.Message);
                if (failed < 5) RunLog.Write($"Detail lookup failed for {job.Title}: {ex.Message}");
                result.Add(job);
                failed++;
                if (ex is HttpRequestException { StatusCode: (HttpStatusCode)423 or HttpStatusCode.TooManyRequests })
                {
                    // The site is limiting requests: more lookups now would only make it worse. Next poll tries again.
                    logger.LogWarning("{Site}: detail lookups refused ({Error}); skipping the rest this poll", t.Name, ex.Message);
                    failedInARow = 5;
                    continue;
                }
                if (++failedInARow == 5)
                    logger.LogWarning("{Site}: 5 detail lookups failed in a row ({Error}); skipping the rest this poll", t.Name, ex.Message);
            }
        }

        if (looked > 0) logger.LogDebug("{Site}: {Looked} detail lookups, {Failed} failed", t.Name, looked, failed);
        if (looked > 0) RunLog.Write($"Detail lookups for {looked} new jobs: {looked - failed} read, {failed} failed" +
                                     (failedInARow >= 5 ? "; the rest were skipped this run" : ""));
        return result;
    }

    public static bool NeedsDetail(JobPosting job, DetailSpec d) =>
        d.When.All(w => Regex.IsMatch(job.Get(w.Key) ?? "", w.Value, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));

    private Task<string> FetchAsync(HttpClient http, SiteTemplate t, Uri uri, string? body, CancellationToken ct, ListingVersion? version = null) =>
        SendAsync(http, t.Name, new HttpMethod(t.Request.Method.ToUpperInvariant()), uri,
            t.Request.Headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)),
            body, t.Request.Headers.GetValueOrDefault("Content-Type"), ct, version: version, sendUri: Authorize(t, uri));

    /// <summary>The address actually sent: with credentials added for templates that need them ("auth"); logs show the plain one.</summary>
    private Uri Authorize(SiteTemplate t, Uri uri) => t.Request.Auth switch
    {
        null or "" => uri,
        "adzuna" => (adzuna ?? throw new HttpRequestException("Adzuna isn't available here.")).Authorize(uri),
        var other => throw new HttpRequestException($"Unknown \"auth\": {other}."),
    };

    private async Task<string> SendAsync(HttpClient http, string site, HttpMethod method, Uri uri, IEnumerable<KeyValuePair<string, string>> headers,
        string? body, string? contentType, CancellationToken ct, bool logSuccess = true, ListingVersion? version = null, Uri? sendUri = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            // A platform that refused JobScraper is left alone until its pause ends: nothing is sent.
            if (HostGroups.PausedFor(uri.Host) is { } paused)
            {
                RunLog.Write($"Not sent: {paused.Platform} is paused until {paused.UntilUtc.ToLocalTime():MMM d, h:mm tt} ({paused.Reason})");
                throw new PlatformPausedException(paused);
            }
            using var req = new HttpRequestMessage(method, sendUri ?? uri);
            foreach (var (k, v) in headers)
            {
                req.Headers.Remove(k);
                if (!req.Headers.TryAddWithoutValidation(k, v))
                    logger.LogWarning("{Site}: could not set header {Header}", site, k);
            }
            if (version?.IfNoneMatch is { Length: > 0 } tag) req.Headers.TryAddWithoutValidation("If-None-Match", tag);
            if (body is not null)
            {
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                if (contentType is not null)
                    req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            }

            var started = System.Diagnostics.Stopwatch.StartNew();
            HttpResponseMessage sent;
            try
            {
                sent = await http.SendAsync(req, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                RunLog.Write($"{method} {RunLog.Short(uri)} → no answer in {started.Elapsed.TotalSeconds:0} s (timed out)");
                throw new HttpRequestException($"{uri} didn't answer in {http.Timeout.TotalSeconds:0} seconds");
            }
            catch (HttpRequestException ex)
            {
                RunLog.Write($"{method} {RunLog.Short(uri)} → couldn't connect: {ex.Message}");
                throw;
            }
            using var resp = sent;
            if (resp.StatusCode == HttpStatusCode.NotModified && version is not null)
            {
                RunLog.Write($"{method} {RunLog.Short(uri)} → 304 Not Modified in {started.Elapsed.TotalSeconds:0.0} s");
                HostGroups.Succeeded(uri.Host);
                version.NotModified = true;
                version.ETag = version.IfNoneMatch;
                return "";
            }
            if (resp.IsSuccessStatusCode)
            {
                if (version is not null) version.ETag = resp.Headers.ETag?.ToString();
                var text = await HttpText.ReadAsync(resp.Content, ct);
                if (logSuccess)
                    RunLog.Write($"{method} {RunLog.Short(uri)} → {(int)resp.StatusCode} {resp.ReasonPhrase}, {text.Length / 1024.0:0.#} KB in {started.Elapsed.TotalSeconds:0.0} s" +
                                 (attempt > 1 ? $" (try {attempt})" : ""));
                HostGroups.Succeeded(uri.Host);
                return text;
            }

            var refused = (int)resp.StatusCode is 423 or 429;
            var retryable = refused || resp.StatusCode >= HttpStatusCode.InternalServerError;
            var botCheck = await BotCheck.IsBotCheckAsync(resp, ct);
            RunLog.Write($"{method} {RunLog.Short(uri)} → {(int)resp.StatusCode} {resp.ReasonPhrase} in {started.Elapsed.TotalSeconds:0.0} s" +
                         (botCheck ? " (Cloudflare's bot check page)" : resp.Headers.RetryAfter is { } ra ? $" (Retry-After: {ra})" : "") +
                         (await Snippet(resp, botCheck, ct) is { } snip ? $"\n          answer: {snip}" : ""));
            // A bot check means the platform has decided JobScraper is a bot: retrying only confirms it. Stop, and leave the
            // whole platform alone for a while (longer each time it happens again).
            if (botCheck)
            {
                var pause = HostGroups.Pause(uri.Host, botCheck: true, $"its bot check (Cloudflare) refused a request with HTTP {(int)resp.StatusCode}");
                RunLog.Write($"Stopped: {pause.Platform}'s bot check refused JobScraper. Its companies aren't checked until " +
                             $"{pause.UntilUtc.ToLocalTime():MMM d, h:mm tt} ({(pause.UntilUtc - DateTime.UtcNow).TotalHours:0.#} h)");
                logger.LogWarning("{Site}: {Platform}'s bot check refused a request; leaving it alone until {Until}", site, pause.Platform, pause.UntilUtc.ToLocalTime());
                throw new HttpRequestException($"{(int)resp.StatusCode} {resp.ReasonPhrase} from {uri} ({pause.Platform}'s bot check refused it; " +
                                               $"its companies are paused until {pause.UntilUtc.ToLocalTime():MMM d, h:mm tt})", null, resp.StatusCode);
            }
            if (!retryable || attempt >= MaxAttempts)
            {
                var why = "";
                if (refused)
                {
                    var pause = HostGroups.Pause(uri.Host, botCheck: false, $"it kept refusing requests (HTTP {(int)resp.StatusCode})");
                    why = $" (the site is limiting requests; its companies are paused until {pause.UntilUtc.ToLocalTime():h:mm tt})";
                }
                throw new HttpRequestException($"{(int)resp.StatusCode} {resp.ReasonPhrase} from {uri}{why}", null, resp.StatusCode);
            }

            var wait = RetryWait(resp.Headers.RetryAfter, attempt);
            RunLog.Write($"Waiting {wait.TotalSeconds:0.0} s, then try {attempt + 1} of {MaxAttempts}");
            logger.LogWarning("{Site}: {Status} from {Uri}, retrying in {Wait:0.#}s", site, (int)resp.StatusCode, uri, wait.TotalSeconds);
            await Task.Delay(wait, ct);
        }
    }

    /// <summary>The start of an error answer, for the run log (not for bot check pages, which are only script).</summary>
    private static async Task<string?> Snippet(HttpResponseMessage resp, bool botCheck, CancellationToken ct)
    {
        if (botCheck) return null;
        try
        {
            var text = await HttpText.ReadAsync(resp.Content, ct);
            if (resp.Content.Headers.ContentType?.MediaType is "text/html")
                text = Regex.Replace(Regex.Replace(text, "<(script|style)[^>]*>.*?</\\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase), "<[^>]+>", " ");
            text = Regex.Replace(text, "\\s+", " ").Trim();
            return text.Length == 0 ? null : text.Length > 300 ? text[..300] + "…" : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Tries per request, counting the first.</summary>
    public const int MaxAttempts = 4;

    /// <summary>First wait before a retry when the site doesn't say (Retry-After); it doubles each time. Tests shorten it.</summary>
    public static TimeSpan RetryBase { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The site's Retry-After when it gives one (capped at 2 minutes), else exponential backoff with jitter: about 4, 8, 16 s,
    /// each anywhere from 75% to 125% of that so several sites don't retry in step.
    /// </summary>
    public static TimeSpan RetryWait(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter, int attempt)
    {
        var asked = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (asked is { } a && a > TimeSpan.Zero) return a < TimeSpan.FromMinutes(2) ? a : TimeSpan.FromMinutes(2);
        var exp = RetryBase * Math.Pow(2, attempt - 1);
        return exp * (0.75 + Random.Shared.NextDouble() * 0.5);
    }

    private static bool AsksForPageSize(SiteTemplate t) =>
        (t.Request.Url + t.Request.Body?.ToJsonString()).Contains("${pageSize}", StringComparison.Ordinal);

    private static bool UsesPagingTokens(SiteTemplate t)
    {
        var text = t.Request.Url + t.Request.Body?.ToJsonString();
        return text.Contains("${page}") || text.Contains("${offset}");
    }

    /// <summary>Replaces runtime paging tokens. A quoted token in a JSON body (<c>"${offset}"</c>) becomes a bare number.</summary>
    public sealed record ScrapeResult(IReadOnlyList<JobPosting> Jobs, IReadOnlyList<JobPosting> Listed, bool Complete)
    {
        /// <summary>The site said its listing hasn't changed since the last check (HTTP 304): nothing was read.</summary>
        public bool Unchanged { get; init; }
    }

    private static string Fill(string s, int page, int offset, int pageSize, string partition)
    {
        foreach (var (name, value) in new[] { ("page", page), ("offset", offset), ("pageSize", pageSize) })
            s = s.Replace($"\"${{{name}}}\"", value.ToString()).Replace($"${{{name}}}", value.ToString());
        return s.Replace("${partition}", partition);
    }

    private static bool PassesFilters(JobPosting j, FilterSpec? f)
    {
        if (f is null) return true;
        static bool Any(string? text, List<string> terms) =>
            text is not null && terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));

        if (f.TitleInclude.Count > 0 && !Any(j.Title, f.TitleInclude)) return false;
        if (f.TitleExclude.Count > 0 && Any(j.Title, f.TitleExclude)) return false;
        if (f.LocationInclude.Count > 0 && !Any(j.Location, f.LocationInclude)) return false;
        return true;
    }
}
