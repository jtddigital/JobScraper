using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using JobScraper.Scraping;
using JobScraper.Templates;

namespace JobScraper.Matching;

/// <summary>A job as the AI commands see it (one CSV row).</summary>
public sealed record AiJob(string Site, string? JobId, string Title, string? Company, string? Location, string? Department, string? Url)
{
    /// <summary>Stable identity for cached results: the posting URL survives an Excel round trip better than a numeric id.</summary>
    public string Key => $"{Site}|{(string.IsNullOrWhiteSpace(Url) ? $"{JobId}|{Title}" : Url.Trim())}".ToLowerInvariant();

    public static AiJob FromRow(JobScraper.Jobs.CsvTable t, string[] r) => new(
        t.Get(r, "Site"), Blank(t.Get(r, "JobId")), t.Get(r, "Title"), Blank(t.Get(r, "Company")),
        Blank(t.Get(r, "Location")), Blank(t.Get(r, "Department")), Blank(t.Get(r, "Url")));

    private static string? Blank(string s) => s.Length == 0 ? null : s;
}

/// <summary>The fetched posting: its text, where it came from, and what went wrong (if anything).</summary>
public sealed record PostingText(string? Text, string Source, string? Problem);

/// <summary>Fetches the full text of a job posting, using the site template's <see cref="PostingSpec"/> when it has one.</summary>
public sealed partial class PostingFetcher(IHttpClientFactory httpFactory)
{
    private static readonly HtmlParser Parser = new();

    public async Task<PostingText> FetchAsync(SiteTemplate? site, AiJob job, int maxChars, CancellationToken ct)
    {
        var spec = site?.Posting ?? new PostingSpec();
        var url = spec.Url.Replace("${id}", job.JobId ?? "").Replace("${url}", job.Url ?? "");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return new PostingText(null, url, "no usable URL");

        string body;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (spec.Type == "json")
            {
                foreach (var (k, v) in site?.Request.Headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) ?? [])
                    req.Headers.TryAddWithoutValidation(k, v);
            }
            else
            {
                req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
            }
            using var resp = await httpFactory.CreateClient(SiteScraper.HttpClientName).SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new PostingText(null, url, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            body = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new PostingText(null, url, ex.Message);
        }

        if (spec.ContentRegex is not null)
        {
            var m = Regex.Match(body, spec.ContentRegex, RegexOptions.Singleline, TimeSpan.FromSeconds(5));
            if (!m.Success) return new PostingText(null, url, "the posting's contentRegex did not match the page");
            body = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
        }

        string? text;
        try
        {
            text = spec.Type switch
            {
                "json" => FromJson(body, spec.Path ?? "description"),
                "html" => FromHtml(body, spec.Path ?? "body"),
                "jsonld" => FromJsonLd(body, spec.Path ?? "description"),
                _ => FromJsonLd(body, "description") is { Length: >= 50 } described ? described : MainText(body) is { Length: >= 400 } main ? main : null,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new PostingText(null, url, $"could not read the response: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length < 50)
            return new PostingText(null, url, "no posting text found on the page (it may be rendered by JavaScript; add a \"posting\" section to the site's template)");
        if (text.Length > maxChars)
            return new PostingText(text[..maxChars], url, $"posting text cut from {text.Length:N0} to {maxChars:N0} characters");
        return new PostingText(text, url, null);
    }

    private static string? FromJson(string body, string paths)
    {
        using var doc = JsonDocument.Parse(body);
        var parts = new List<string>();
        foreach (var part in paths.Split(" + "))
            parts.AddRange(JsonPath.Select(doc.RootElement, part.Trim()).Select(JsonPath.ToText).Where(s => !string.IsNullOrWhiteSpace(s))!);
        return parts.Count == 0 ? null : string.Join("\n\n", parts.Select(ToText));
    }

    private static string? FromHtml(string body, string selector)
    {
        using var doc = Parser.ParseDocument(body);
        var el = doc.QuerySelector(selector);
        return el is null ? null : ElementText(el);
    }

    private static string? FromJsonLd(string body, string path)
    {
        using var doc = Parser.ParseDocument(body);
        foreach (var script in doc.QuerySelectorAll("script[type='application/ld+json']"))
        {
            try
            {
                using var json = JsonDocument.Parse(script.TextContent, new JsonDocumentOptions { AllowTrailingCommas = true });
                if (FindJobPosting(json.RootElement) is not { } posting) continue;
                var values = JsonPath.Select(posting, path).Select(JsonPath.ToText).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (values.Count > 0) return ToText(string.Join("\n\n", values!));
            }
            catch (JsonException)
            {
                // Some sites put invalid JSON in these tags; try the next one.
            }
        }
        return null;
    }

    /// <summary>Fallback: the readable text of the page's main content area (navigation, scripts and forms removed).</summary>
    private static string? MainText(string body)
    {
        using var doc = Parser.ParseDocument(body);
        foreach (var junk in doc.QuerySelectorAll("nav, header, footer, aside, form, button, [role=navigation], [aria-hidden=true]").ToList())
            junk.Remove();
        var main = doc.QuerySelector("main, article, [role=main], #content, .content") ?? doc.Body;
        return main is null ? null : ElementText(main);
    }

    private static JsonElement? FindJobPosting(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    if (FindJobPosting(item) is { } hit) return hit;
                return null;
            case JsonValueKind.Object:
                if (e.TryGetProperty("@type", out var type) && JsonPath.ToText(type)?.Contains("JobPosting") == true) return e;
                return e.TryGetProperty("@graph", out var graph) ? FindJobPosting(graph) : null;
            default:
                return null;
        }
    }

    /// <summary>Turns a value that may be HTML (or entity-encoded HTML, as Greenhouse sends) into readable text.</summary>
    public static string ToText(string value)
    {
        if (value.Contains("&lt;")) value = WebUtility.HtmlDecode(value);
        if (!LooksLikeHtml().IsMatch(value)) return Tidy(WebUtility.HtmlDecode(value));
        using var doc = Parser.ParseDocument($"<body>{value}</body>");
        return doc.Body is null ? Tidy(value) : ElementText(doc.Body);
    }

    private static readonly HashSet<string> BlockTags =
    [
        "P", "DIV", "UL", "OL", "BR", "H1", "H2", "H3", "H4", "H5", "H6", "TR", "TABLE", "SECTION", "ARTICLE",
        "BLOCKQUOTE", "PRE", "DD", "DT", "DL", "HR",
    ];

    private static string ElementText(IElement root)
    {
        foreach (var junk in root.QuerySelectorAll("script, style, noscript, svg, template, iframe").ToList()) junk.Remove();
        var sb = new StringBuilder();
        Walk(root, sb);
        return Tidy(sb.ToString());
    }

    private static void Walk(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    sb.Append(text.Data);
                    break;
                case IElement el:
                    if (el.TagName == "LI") sb.Append("\n- ");
                    else if (BlockTags.Contains(el.TagName)) sb.Append('\n');
                    Walk(el, sb);
                    if (BlockTags.Contains(el.TagName)) sb.Append('\n');
                    break;
            }
        }
    }

    private static string Tidy(string s)
    {
        s = HorizontalSpace().Replace(s, " ");
        s = SpaceAroundNewline().Replace(s, "\n");
        return ManyNewlines().Replace(s, "\n\n").Trim();
    }

    [GeneratedRegex(@"<[a-zA-Z][^>]*>")]
    private static partial Regex LooksLikeHtml();

    [GeneratedRegex(@"[ \t \f\v]+")]
    private static partial Regex HorizontalSpace();

    [GeneratedRegex(@" ?\r?\n ?")]
    private static partial Regex SpaceAroundNewline();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewlines();
}
