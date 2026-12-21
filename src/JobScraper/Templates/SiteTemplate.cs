using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace JobScraper.Templates;

/// <summary>
/// A fully-resolved scraping template for one career site: the site file merged over its preset
/// (if any) with all <c>{{var}}</c> placeholders substituted.
/// </summary>
public sealed class SiteTemplate
{
    /// <summary>Unique site name; recorded with each job and used as part of the dedupe key.</summary>
    public string Name { get; set; } = "";

    /// <summary>Company name written to the CSV when no <c>company</c> field mapping is given.</summary>
    public string? Company { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>The company's careers page or job board, for people (presets give their platform's board page).</summary>
    public string? CareersUrl { get; set; }

    /// <summary>
    /// A job search across many job boards (Adzuna): its jobs are often copies of jobs other sites list. A job already in
    /// the list from another site isn't added again, a company site's later copy replaces this one, and jobs aren't marked
    /// "no longer posted" when they leave the search.
    /// </summary>
    public bool Aggregator { get; set; }

    /// <summary>Overrides the global poll interval for this site.</summary>
    public int? IntervalMinutes { get; set; }

    /// <summary><c>json</c> for JSON APIs (most ATS platforms), <c>html</c> for server-rendered pages.</summary>
    public string Type { get; set; } = "json";

    public RequestSpec Request { get; set; } = new();

    /// <summary>
    /// JSON: path to the array of job items (e.g. <c>jobs</c>, <c>data.results</c>, <c>$</c> for a root array).
    /// HTML: CSS selector matching one element per job.
    /// </summary>
    public string Items { get; set; } = "$";

    /// <summary>
    /// HTML only: when the server wraps the HTML in a JSON response (e.g. <c>{"results": "&lt;ul&gt;..."}</c>),
    /// the JSON path of that HTML string.
    /// </summary>
    public string? ContentPath { get; set; }

    /// <summary>
    /// Optional regex applied to every listing response before parsing; its first group is what gets parsed.
    /// For pages that embed their job list as JSON in a script (e.g. <c>window.pageData = {...};</c>).
    /// </summary>
    public string? ContentRegex { get; set; }

    /// <summary>Optional per-job follow-up request for values the listing lacks, such as an exact posting date.</summary>
    public DetailSpec? Detail { get; set; }

    /// <summary>How the AI <c>analyze</c> command gets a job's full posting text. Defaults to the job's own page.</summary>
    public PostingSpec? Posting { get; set; }

    /// <summary>Maps CSV columns (id, title, company, location, department, url, posted) to item values.</summary>
    public Dictionary<string, FieldSpec> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PaginationSpec? Pagination { get; set; }

    public FilterSpec? Filters { get; set; }

    /// <summary>Where the template was loaded from (for logging).</summary>
    [JsonIgnore] public string SourceFile { get; set; } = "";
}

public sealed class RequestSpec
{
    public string Url { get; set; } = "";
    public string Method { get; set; } = "GET";
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional JSON body (for POST APIs such as Workday). May contain <c>${page}</c>/<c>${offset}</c>/<c>${pageSize}</c>.</summary>
    public JsonNode? Body { get; set; }

    /// <summary>Credentials added only when the request is sent (never in the template or logs): "adzuna".</summary>
    public string? Auth { get; set; }

    /// <summary>
    /// Optional: run the listing once per value, substituting <c>${partition}</c> in the URL/body, and merge the results.
    /// For sites that stop paging after a fixed depth: split by a filter (e.g. job function) so each listing stays shallow.
    /// </summary>
    public List<string>? Partitions { get; set; }
}

/// <summary>
/// Page-number or offset paging. The request URL/body reference <c>${page}</c>, <c>${offset}</c> and
/// <c>${pageSize}</c>; paging stops when a page yields no items, no unseen items, or <see cref="MaxPages"/> is hit.
/// For HTML sites, <see cref="NextSelector"/> can follow a "next page" link instead.
/// </summary>
public sealed class PaginationSpec
{
    public int PageSize { get; set; } = 20;
    public int StartPage { get; set; } = 1;
    public int MaxPages { get; set; } = 25;

    /// <summary>
    /// Optional: routine checks read only this many pages (a listing that shows the newest jobs first has the new ones
    /// there); the whole listing is read every <see cref="FullEveryHours"/>, which is also when jobs no longer posted are
    /// noticed. For big listings on platforms that limit requests (Workday).
    /// </summary>
    public int? QuickPages { get; set; }

    public int FullEveryHours { get; set; } = 24;

    /// <summary>
    /// The listing shows the newest jobs first. A quick check then stops at the first page with no job that isn't already
    /// in the list (usually page 1), since older pages hold only older jobs.
    /// </summary>
    public bool NewestFirst { get; set; }

    /// <summary>
    /// A page with fewer jobs than <see cref="PageSize"/> is the last one (so no request is made just to find the end). On
    /// by itself when the request asks for ${pageSize} jobs and the site gives no total; set it for sites with a fixed page size.
    /// </summary>
    public bool ShortPageEnds { get; set; }

    /// <summary>JSON path to the total result count, if the API returns one.</summary>
    public string? Total { get; set; }

    /// <summary>HTML only: CSS selector of the "next page" link.</summary>
    public string? NextSelector { get; set; }

    /// <summary>Milliseconds to wait between page requests.</summary>
    public int DelayMs { get; set; } = 500;
}

/// <summary>
/// A request per job, made only for jobs that are about to be recorded (so each job costs one lookup, once) and only
/// when <see cref="When"/> matches. Values it finds replace the listing's values.
/// </summary>
public sealed class DetailSpec
{
    /// <summary>The job's detail URL. <c>${id}</c> and <c>${url}</c> are replaced with the job's values.</summary>
    public string Url { get; set; } = "${url}";

    /// <summary>
    /// <c>json</c>: JSON paths into the response. <c>html</c>: CSS selectors (with <c>attr</c>). <c>jsonld</c>: JSON paths into the
    /// page's schema.org JobPosting markup (most career sites embed it for search engines; e.g. <c>datePosted</c>).
    /// </summary>
    public string Type { get; set; } = "json";

    /// <summary>Field name → regex the job's current value must match (a missing value is ""). Omit to look up every new job.</summary>
    public Dictionary<string, string> When { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, FieldSpec> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pause between lookups.</summary>
    public int DelayMs { get; set; } = 300;

    /// <summary>
    /// At most this many lookups per check. A new company's first check can find hundreds of jobs: the rest are recorded with
    /// what the listing says (e.g. "Posted 30+ days ago") instead of a request each.
    /// </summary>
    public int MaxPerRun { get; set; } = 25;
}

/// <summary>Where a job's full description lives. Only fetched for jobs being analyzed (short-listed ones).</summary>
public sealed class PostingSpec
{
    /// <summary><c>${id}</c> and <c>${url}</c> are replaced with the job's values.</summary>
    public string Url { get; set; } = "${url}";

    /// <summary>
    /// <c>auto</c> (default): the page's schema.org JobPosting description, else the page's main text.
    /// <c>json</c>: JSON path(s) into the response, " + " joins several (HTML inside is turned into text).
    /// <c>html</c>: a CSS selector. <c>jsonld</c>: a path into the page's JobPosting markup.
    /// </summary>
    public string Type { get; set; } = "auto";

    public string? Path { get; set; }

    /// <summary>Optional regex applied to the response first; its first group is what gets read (e.g. JSON embedded in a page script).</summary>
    public string? ContentRegex { get; set; }
}

public sealed class FilterSpec
{
    /// <summary>Keep a job only if its title contains at least one of these (case-insensitive).</summary>
    public List<string> TitleInclude { get; set; } = [];
    public List<string> TitleExclude { get; set; } = [];
    public List<string> LocationInclude { get; set; } = [];
}

/// <summary>
/// How to pull one value out of a job item. In a template it may be written as a plain string
/// (a JSON path or CSS selector) or as an object.
/// </summary>
[JsonConverter(typeof(FieldSpecConverter))]
public sealed class FieldSpec
{
    /// <summary>JSON path relative to the item, or CSS selector relative to the item element ("" = the item itself).</summary>
    public string? Path { get; set; }

    /// <summary>HTML only: attribute to read instead of the element's text (e.g. <c>href</c>).</summary>
    public string? Attr { get; set; }

    /// <summary>Optional regex; the first capture group (or whole match) becomes the value.</summary>
    public string? Regex { get; set; }

    /// <summary>Optional format string; <c>{0}</c> is replaced with the value (e.g. building a URL from an id).</summary>
    public string? Format { get; set; }

    /// <summary>A literal value, used instead of Path.</summary>
    public string? Const { get; set; }

    /// <summary>Optional transform: <c>epochMs</c>, <c>epochS</c>, <c>join</c> (arrays), <c>absoluteUrl</c>.</summary>
    public string? Transform { get; set; }
}
