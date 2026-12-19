using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobScraper.Scraping;
using JobScraper.Templates;

namespace JobScraper.Companies;

/// <summary>A way to scrape a company: a preset and its vars, and where it was found.</summary>
/// <summary>A way to scrape a company: a preset and its vars, where it was found (<see cref="Source"/>) and how (<see cref="Evidence"/>).</summary>
public sealed record BoardCandidate(string Preset, Dictionary<string, string> Vars, string Source, string? Url, string? Evidence = null)
{
    /// <summary>For settings written from scratch (no preset): the whole site object.</summary>
    public System.Text.Json.Nodes.JsonObject? Template { get; init; }
}

/// <summary>A page as read: where it ended up, its HTTP status, and its HTML (null when it couldn't be read).</summary>
public sealed record PageRead(Uri? FinalUrl, int? Status, string? Html, string? Error);

/// <summary>What a trial scrape found (nothing is saved).</summary>
public sealed record TrialResult(bool Ok, int Jobs, bool Complete, string[] Sample, string? Error, int Ms);

public sealed record CheckedCandidate(BoardCandidate Candidate, TrialResult Trial);

/// <summary>
/// Finds a company's job board without AI: a job-board URL is recognized directly; a careers page is read for links to
/// job boards (and for the markers of platforms that run on the company's own domain); failing that, the company's name
/// is tried as a board name on the platforms whose boards are named that way. Every candidate is checked with a trial scrape.
/// </summary>
public sealed partial class BoardFinder(SiteScraper scraper, SiteCatalog catalog, IHttpClientFactory httpFactory, ILogger<BoardFinder> logger)
{
    public const string HttpClientName = "board-finder";

    /// <summary>JobScraper's own user agent (the iCIMS presets send it too).</summary>
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) JobScraper/1.0";

    // ---------- job-board URLs ----------

    private static readonly (Regex Pattern, string Preset, string[] Vars)[] BoardUrls =
    [
        (new(@"^https?://(?:boards|job-boards)(?:\.eu)?\.greenhouse\.io/(?:embed/job_board\?for=)?([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "greenhouse", ["board"]),
        (new(@"^https?://boards-api\.greenhouse\.io/v1/boards/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "greenhouse", ["board"]),
        (new(@"^https?://jobs\.(?:eu\.)?lever\.co/([A-Za-z0-9_.-]+)", RegexOptions.IgnoreCase), "lever", ["company"]),
        (new(@"^https?://jobs\.ashbyhq\.com/([A-Za-z0-9_.%-]+)", RegexOptions.IgnoreCase), "ashby", ["board"]),
        (new(@"^https?://(?:jobs|careers)\.smartrecruiters\.com/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "smartrecruiters", ["company"]),
        (new(@"^https?://([A-Za-z0-9-]+)\.(wd\d+)\.myworkdayjobs\.com/(?:[a-z]{2}-[A-Z]{2}/)?([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "workday", ["tenant", "wd", "site"]),
        (new(@"^https?://apply\.workable\.com/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "workable", ["account"]),
        (new(@"^https?://([A-Za-z0-9-]+)\.bamboohr\.com", RegexOptions.IgnoreCase), "bamboohr", ["company"]),
        (new(@"^https?://jobs\.jobvite\.com/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "jobvite", ["company"]),
        (new(@"^https?://ats\.rippling\.com/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase), "rippling", ["board"]),
        (new(@"^https?://recruiting\.paylocity\.com/recruiting/jobs/(?:All|Details/\d+)/([0-9a-f-]{36})", RegexOptions.IgnoreCase), "paylocity", ["guid"]),
        (new(@"^https?://(recruiting2?\.ultipro\.com)/([A-Za-z0-9]+)/JobBoard/([0-9a-f-]{36})", RegexOptions.IgnoreCase), "ukg", ["host", "tenant", "board"]),
        (new(@"^https?://([A-Za-z0-9.-]+\.oraclecloud\.com)/hcmUI/CandidateExperience/[a-z]{2}/sites/([A-Za-z0-9_]+)", RegexOptions.IgnoreCase), "oracle", ["host", "site"]),
        (new(@"^https?://((?!www\.|app\.|api\.|support\.|career\.)[A-Za-z0-9-]+\.(?:[a-z]{2}\.)?teamtailor\.com)(?:/|$)", RegexOptions.IgnoreCase), "teamtailor", ["host"]),
        (new(@"^https?://((?!www\.|community\.|social\.|careers\.icims|developer\.|login\.)[A-Za-z0-9-]+\.icims\.com)(?:/|$)", RegexOptions.IgnoreCase), "icims", ["host"]),
    ];

    private static readonly HashSet<string> NotBoards = new(StringComparer.OrdinalIgnoreCase)
    {
        "embed", "v1", "api", "static", "assets", "js", "css", "images", "search", "jobs", "job", "en-US", "careers", "wday", "www",
    };

    /// <summary>The preset and vars a job-board URL points at, or null.</summary>
    public static BoardCandidate? ParseBoardUrl(string url, string source = "url")
    {
        url = url.Trim();
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        foreach (var (pattern, preset, names) in BoardUrls)
        {
            var m = pattern.Match(url);
            if (!m.Success) continue;
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < names.Length; i++) vars[names[i]] = WebUtility.UrlDecode(m.Groups[i + 1].Value);
            if (vars.Values.Any(NotBoards.Contains)) continue;
            if (preset == "ukg" && vars["host"].Equals("recruiting.ultipro.com", StringComparison.OrdinalIgnoreCase)) vars.Remove("host"); // the preset's default
            if (preset == "workday") vars["tenant"] = vars["tenant"].ToLowerInvariant();
            return new BoardCandidate(preset, vars, source, url);
        }
        return null;
    }

    [GeneratedRegex(@"https?:(?://|\\/\\/)(?:[^\s""'<>()\\]|\\/)+", RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteUrl();

    [GeneratedRegex(@"(?:href|src|data-src|data-url|action)\s*=\s*[""']([^""'#]+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex LinkAttr();

    [GeneratedRegex(@"<iframe\b[^>]*?\b(?:data-src|src)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex IframeSrc();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*[""']([^""'#]+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Anchor();

    /// <summary>Job boards a page links to, and the platforms it runs on itself (from markers in its source).</summary>
    public static List<BoardCandidate> FromPage(Uri page, string html)
    {
        var found = new List<BoardCandidate>();
        void Add(string raw, string evidence)
        {
            var u = WebUtility.HtmlDecode(raw.Replace("\\/", "/"));
            if (Uri.TryCreate(page, u, out var abs)) u = abs.ToString();
            if (ParseBoardUrl(u, "page") is { } c) found.Add(c with { Url = u, Evidence = evidence });
        }
        // Where it was found, most telling first (a board embedded in the page is the page's own job list).
        Add(page.ToString(), "the page itself is the job board");
        foreach (Match m in IframeSrc().Matches(html)) Add(m.Groups[1].Value, "embedded in the page, in an iframe");
        foreach (Match m in Anchor().Matches(html))
        {
            var text = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(m.Groups[2].Value, "<[^>]+>", " ")), @"\s+", " ").Trim();
            if (text.Length > 60) text = text[..60] + "…";
            Add(m.Groups[1].Value, text.Length > 0 ? $"linked from the page (“{text}”)" : "linked from the page");
        }
        foreach (Match m in LinkAttr().Matches(html)) Add(m.Groups[1].Value, "in the page's code");
        foreach (Match m in AbsoluteUrl().Matches(html)) Add(m.Value, "in the page's code");

        var host = page.Host;
        if (html.Contains("phApp", StringComparison.Ordinal) && Regex.Match(html, @"""refNum""\s*:\s*""([A-Za-z0-9]+)""") is { Success: true } rm)
        {
            var path = Regex.Match(page.AbsolutePath, @"^/([a-z]{2,10})/([a-z]{2})(?:/|$)", RegexOptions.IgnoreCase);
            found.Add(new BoardCandidate("phenom", new(StringComparer.OrdinalIgnoreCase)
            {
                ["host"] = host, ["refNum"] = rm.Groups[1].Value, ["country"] = path.Success ? path.Groups[1].Value : "us",
                ["lang"] = path.Success ? path.Groups[2].Value : "en",
            }, "page", page.ToString(), "the page is a Phenom career site (its code has phApp and a refNum)"));
        }
        if (html.Contains("eightfold", StringComparison.OrdinalIgnoreCase) &&
            Regex.Match(html, @"domain[""']?\s*[:=]\s*[""']?([a-z0-9-]+(?:\.[a-z0-9-]+)+)", RegexOptions.IgnoreCase) is { Success: true } dm)
            found.Add(new BoardCandidate("eightfold", new(StringComparer.OrdinalIgnoreCase) { ["host"] = host, ["domain"] = dm.Groups[1].Value }, "page", page.ToString(),
                "the page is an Eightfold career site (its code mentions eightfold)"));
        if (Regex.IsMatch(html, @"rmkcdn|successfactors|jobTitle-link", RegexOptions.IgnoreCase))
            found.Add(new BoardCandidate("successfactors", new(StringComparer.OrdinalIgnoreCase) { ["host"] = host }, "page", page.ToString(),
                "the page is an SAP SuccessFactors career site"));
        // iCIMS career sites on the company's domain (built on Jibe) have a job API at /api/jobs.
        if (Regex.IsMatch(html, @"jibe-container|jibecdn\.com|jibe\.config", RegexOptions.IgnoreCase) && !host.EndsWith("icims.com", StringComparison.OrdinalIgnoreCase))
            found.Add(new BoardCandidate("icims-site", new(StringComparer.OrdinalIgnoreCase) { ["host"] = host }, "page", page.ToString(),
                "the page is an iCIMS career site (built on Jibe)"));
        if (html.Contains("teamtailor-cdn.com", StringComparison.OrdinalIgnoreCase) && !host.EndsWith("teamtailor.com", StringComparison.OrdinalIgnoreCase))
            found.Add(new BoardCandidate("teamtailor", new(StringComparer.OrdinalIgnoreCase) { ["host"] = host }, "page", page.ToString(),
                "the page is a Teamtailor career site (it loads from teamtailor-cdn.com)"));
        if (Regex.IsMatch(html, @"tbcdn\.talentbrew|radancy", RegexOptions.IgnoreCase))
            found.Add(new BoardCandidate("radancy", new(StringComparer.OrdinalIgnoreCase) { ["host"] = host }, "page", page.ToString(),
                "the page is a Radancy (TalentBrew) career site"));
        return Distinct(found);
    }

    public static List<BoardCandidate> Distinct(IEnumerable<BoardCandidate> list) =>
        [.. list.GroupBy(c => c.Preset + "|" + string.Join("|", c.Vars.OrderBy(v => v.Key).Select(v => $"{v.Key}={v.Value.ToLowerInvariant()}"))).Select(g => g.First())];

    /// <summary>Board names to try for a company: "Acme Bio, Inc." gives acmebio, acme-bio, acme.</summary>
    public static List<string> GuessNames(string company)
    {
        var words = Regex.Replace(company.ToLowerInvariant(), @"\b(inc|llc|ltd|plc|corp|corporation|co|company|gmbh|ag|sa|the)\b\.?", " ")
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries).Select(w => Regex.Replace(w, "[^a-z0-9]", "")).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return [];
        return [.. new[] { string.Concat(words), string.Join("-", words), words[0] }.Where(w => w.Length >= 2).Distinct()];
    }

    private static readonly char[] Separators = [' ', ',', '.', '&', '(', ')', '/', '\''];

    // ---------- finding ----------

    /// <summary>Candidates for a company, from a URL (a job board or a careers page) and/or guessed board names; each checked.</summary>
    public async Task<List<CheckedCandidate>> FindAsync(string company, string? url, CancellationToken ct, bool guess = true)
    {
        var candidates = new List<BoardCandidate>();
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (ParseBoardUrl(url) is { } direct)
            {
                candidates.Add(direct);
                if (direct.Preset == "icims") candidates.AddRange(await ScanPagesAsync($"https://{direct.Vars["host"]}/jobs/search?ss=1&in_iframe=1", ct));
            }
            else candidates.AddRange(await ScanPagesAsync(url, ct));
        }
        if (candidates.Count == 0 && guess)
            foreach (var name in GuessNames(company).Take(2))
            {
                candidates.Add(new BoardCandidate("greenhouse", new(StringComparer.OrdinalIgnoreCase) { ["board"] = name }, "guess", null));
                candidates.Add(new BoardCandidate("lever", new(StringComparer.OrdinalIgnoreCase) { ["company"] = name }, "guess", null));
                candidates.Add(new BoardCandidate("ashby", new(StringComparer.OrdinalIgnoreCase) { ["board"] = name }, "guess", null));
            }
        return await CheckAsync(company, Distinct(candidates).Take(8).ToList(), ct);
    }

    /// <summary>Reads a careers page (and up to three of its job pages on the same site) for job boards.</summary>
    public async Task<List<BoardCandidate>> ScanPagesAsync(string url, CancellationToken ct)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var start) || start.Scheme is not ("http" or "https")) return [];
        var found = new List<BoardCandidate>();
        var (page, html) = await GetAsync(start, ct);
        if (html is null) return [];
        if (ScriptRedirect(page!, html) is { } moved)
        {
            var (p2, h2) = await GetAsync(moved, ct);
            if (h2 is not null) (page, html) = (p2, h2);
        }
        found.AddRange(FromPage(page!, html));
        if (found.Count > 0) return found;

        var next = LinkAttr().Matches(html).Select(m => Uri.TryCreate(page, WebUtility.HtmlDecode(m.Groups[1].Value), out var u) ? u : null)
            .Where(u => u is not null && u.Host.EndsWith(RootDomain(page!.Host), StringComparison.OrdinalIgnoreCase) &&
                        Regex.IsMatch(u.AbsolutePath, @"career|job|opening|position|join|work-with", RegexOptions.IgnoreCase) && u != page)
            .Select(u => u!).DistinctBy(u => u.GetLeftPart(UriPartial.Path)).Take(3);
        foreach (var u in next)
        {
            var (p2, h2) = await GetAsync(u, ct);
            if (h2 is not null) found.AddRange(FromPage(p2!, h2));
        }
        return Distinct(found);
    }

    /// <summary>A page that only sends you elsewhere with a script (as an iCIMS portal does when the company's own site lists the jobs).</summary>
    public static Uri? ScriptRedirect(Uri page, string html)
    {
        if (html.Length > 5000) return null;
        var m = Regex.Match(html, @"(?:window\.top|window|top|document)\.location(?:\.href)?\s*=\s*['""]([^'""]+)['""]");
        return m.Success && Uri.TryCreate(page, m.Groups[1].Value.Replace("\\/", "/"), out var u) && u.Scheme is "http" or "https" ? u : null;
    }

    private static string RootDomain(string host)
    {
        var parts = host.Split('.');
        return parts.Length <= 2 ? host : string.Join('.', parts[^2..]);
    }

    /// <summary>Reads a page (20 seconds at most), keeping its status and any error for a diagnosis.</summary>
    public async Task<PageRead> ReadPageAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await httpFactory.CreateClient(HttpClientName).GetAsync(url, cts.Token);
            var final = resp.RequestMessage?.RequestUri ?? url;
            if (!resp.IsSuccessStatusCode) return new PageRead(final, (int)resp.StatusCode, null, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            var text = await HttpText.ReadAsync(resp.Content, cts.Token);
            return new PageRead(final, (int)resp.StatusCode, text.Length > 3_000_000 ? text[..3_000_000] : text, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return new PageRead(null, null, null, ex is TaskCanceledException ? "no answer in 20 seconds" : ex.Message);
        }
    }

    private async Task<(Uri?, string?)> GetAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await httpFactory.CreateClient(HttpClientName).GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (null, null);
            var text = await HttpText.ReadAsync(resp.Content, cts.Token);
            return (resp.RequestMessage?.RequestUri ?? url, text.Length > 3_000_000 ? text[..3_000_000] : text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogDebug("Couldn't read {Url}: {Error}", url, ex.Message);
            return (null, null);
        }
    }

    // ---------- checking ----------

    public async Task<List<CheckedCandidate>> CheckAsync(string company, IReadOnlyList<BoardCandidate> candidates, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4);
        var tasks = candidates.Select(async c =>
        {
            await gate.WaitAsync(ct);
            try { return new CheckedCandidate(c, await TrialAsync(SiteObject(company, c), ct)); }
            finally { gate.Release(); }
        });
        var results = await Task.WhenAll(tasks);
        return [.. results.OrderByDescending(r => r.Trial.Ok && r.Trial.Jobs > 0).ThenByDescending(r => r.Trial.Ok).ThenByDescending(r => r.Trial.Jobs)];
    }

    /// <summary>The site object for a candidate, as it would be saved.</summary>
    public static JsonObject SiteObject(string company, BoardCandidate c)
    {
        if (c.Template is { } t)
        {
            var site = (JsonObject)t.DeepClone();
            site["name"] = company.Trim();
            site["company"] = company.Trim();
            return site;
        }
        var vars = new JsonObject();
        foreach (var (k, v) in c.Vars) vars[k] = v;
        return new JsonObject { ["name"] = company.Trim(), ["company"] = company.Trim(), ["preset"] = c.Preset, ["vars"] = vars };
    }

    /// <summary>Scrapes a site object once, without saving anything (stops after 60 seconds).</summary>
    public async Task<TrialResult> TrialAsync(JsonObject raw, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        int Ms() => (int)(DateTime.UtcNow - started).TotalMilliseconds;
        SiteTemplate template;
        try
        {
            template = TemplateLoader.Resolve(raw, catalog.Load().Presets, "(trial)");
            // A trial only needs to show it works: a few pages of the first listing ("at least N jobs" when there are more).
            if (template.Pagination is { } p) p.MaxPages = Math.Min(p.MaxPages, 3);
            if (template.Request.Partitions is { Count: > 1 } parts) template.Request.Partitions = [parts[0]];
        }
        catch (Exception ex)
        {
            return new TrialResult(false, 0, false, [], ex.Message, 0);
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var r = await scraper.ScrapeFullAsync(template, cts.Token);
            var sample = r.Jobs.Select(j => string.IsNullOrWhiteSpace(j.Location) ? j.Title : $"{j.Title} ({j.Location})").Take(8).ToArray();
            return new TrialResult(true, r.Jobs.Count, r.Complete, sample, r.Jobs.Count == 0 ? "It worked, but listed no jobs." : null, Ms());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new TrialResult(false, 0, false, [], "Gave up after 60 seconds.", Ms());
        }
        catch (Exception ex)
        {
            return new TrialResult(false, 0, false, [], Short(ex.Message), Ms());
        }
    }

    private static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;
}
