using System.Text.Json;
using Anthropic.Models.Beta.Messages;
using JobScraper.Matching;

namespace JobScraper.Companies;

/// <summary>What Claude found about where a company lists its jobs.</summary>
public sealed record CompanyLookup(string Website, string CareersUrl, List<FoundBoard> Boards, string Notes);

public sealed record FoundBoard(string Url, string Platform, string Evidence);

/// <summary>
/// Add a company with AI: Claude searches the web for the company's careers page and the job board it uses, and reports
/// the URLs it actually saw. Those URLs are then recognized and checked by <see cref="BoardFinder"/> (Claude's answer is
/// never saved without a working trial scrape). One request with web search and web fetch: usually a few cents.
/// </summary>
public sealed class CompanyAi(AiSettings settings, AnthropicCredentials credentials, BoardFinder finder, ILogger<CompanyAi> logger)
{
    private const string Prompt = """
        You find where a company lists its job openings, for a job scraper. Search the web, open the company's careers page,
        and follow its "see open positions" / "search jobs" links to the page that actually lists the jobs.

        Report the URL of that job board exactly as you saw it (never a guessed URL). Job boards are often hosted on:
        boards.greenhouse.io/<board> or job-boards.greenhouse.io/<board>, jobs.lever.co/<company>, jobs.ashbyhq.com/<board>,
        <tenant>.wd<N>.myworkdayjobs.com/<site>, jobs.smartrecruiters.com/<company>, apply.workable.com/<account>,
        <company>.bamboohr.com/careers, jobs.jobvite.com/<company>, ats.rippling.com/<board>,
        recruiting.paylocity.com/recruiting/jobs/All/<guid>, recruiting.ultipro.com/<tenant>/JobBoard/<guid>,
        <host>.oraclecloud.com/hcmUI/CandidateExperience/en/sites/<site>, <company>.teamtailor.com/jobs (or <company>.na.teamtailor.com),
        careers-<company>.icims.com/jobs (iCIMS; also uscareers- and other prefixes).
        When the jobs are on the company's own domain (for example SAP SuccessFactors, Phenom, Eightfold, Radancy, Teamtailor or iCIMS career
        sites), give the URL of that page. Make sure it's this company's board, not a similarly named company or a recruiter's.
        List the most likely board first. If you can't find one, return no boards and say why in notes.
        """;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };

    private static readonly Dictionary<string, JsonElement> Schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
        {
          "type": "object",
          "properties": {
            "website": { "type": "string", "description": "The company's main website, or empty." },
            "careers_url": { "type": "string", "description": "The company's careers page, or empty." },
            "boards": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "url": { "type": "string", "description": "The job board's URL, as seen." },
                  "platform": { "type": "string", "description": "e.g. Greenhouse, Workday, or the company's own site." },
                  "evidence": { "type": "string", "description": "Where you saw it, in a few words." }
                },
                "required": ["url", "platform", "evidence"],
                "additionalProperties": false
              }
            },
            "notes": { "type": "string" }
          },
          "required": ["website", "careers_url", "boards", "notes"],
          "additionalProperties": false
        }
        """)!;

    public sealed record Result(CompanyLookup Lookup, List<CheckedCandidate> Candidates, double? CostUsd, string Model);

    // ---------- settings for a page without a known job platform ----------

    private const string TemplatePrompt = """
        You write a site template for JobScraper, a program that reads a company's job openings from its careers page.
        No known job platform was found on this page. Work out from the material below where its job list comes from,
        and write a template that reads it. Use only what you see; never invent URLs.

        A template is a JSON object (leave out "name" and "company"; they're added):
        - "type": "html" (CSS selectors), "json" (a JSON API), "xml" (RSS/XML feed) or "js" (a JavaScript value written
          into the page's script, read like JSON: unquoted keys and trailing commas are fine).
        - "request": { "url": "..." } (and "method": "POST" with "body" for a POST API).
        - "contentRegex": optional; its first group is what gets parsed (for "js": the array/object literal in a script).
        - "items": json/xml/js: a path to the list ("$" for the root, "data.jobs"); html: a CSS selector, one element per job.
        - "fields": "title" (required), and "id" or "url" (one is required to tell jobs apart), optionally "location",
          "department", "posted". Each is a path (json/xml/js: "a.b", "a[0].b", "a|b" for the first that has a value; html:
          a CSS selector inside the item, "" for the item itself), or an object { "path": ..., "attr": "href" (html),
          "regex": "first group is kept", "format": "https://example.com{0}", "transform": "date" }.
        - "pagination": only if the list is split into pages: { "pageSize": 20, "maxPages": 10 } with ${page} or ${offset}
          in the URL.
        Relative links in html "href" attributes are made absolute automatically.

        If the page lists no jobs right now but you can see where they'd be (an empty list, an empty array in a script),
        still write the template. If the jobs can't be read without a browser (they only appear after the page's own
        scripts fetch them from somewhere not shown), say so and leave the template empty.
        """;

    private static readonly Dictionary<string, JsonElement> TemplateSchema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
        {
          "type": "object",
          "properties": {
            "possible": { "type": "boolean" },
            "explanation": { "type": "string", "description": "Where the jobs come from, in one or two plain sentences for the user." },
            "template": { "type": "string", "description": "The template as JSON text, or empty." }
          },
          "required": ["possible", "explanation", "template"],
          "additionalProperties": false
        }
        """)!;

    public sealed record TemplateAnswer(bool Possible, string Explanation, string Template);

    /// <summary>
    /// Asks Claude for site settings that read a page's jobs (one request, no tools). <paramref name="tried"/> is an earlier
    /// answer and what went wrong with it, for a second try.
    /// </summary>
    public async Task<(TemplateAnswer Answer, double? CostUsd)> WriteTemplateAsync(string material, string? tried, CancellationToken ct)
    {
        if (credentials.Resolve().Key is null) throw new CompanyException("Add your Anthropic API key in Settings first.");
        var model = settings.Current.Model;
        var text = material + (tried is null ? "" : $"\n\nAn earlier template didn't work:\n{tried}\nWrite a corrected one.");
        var parameters = new MessageCreateParams
        {
            Model = model, MaxTokens = 8000,
            System = new List<BetaTextBlockParam> { new() { Text = TemplatePrompt } },
            Messages = [new BetaUserMessageParam { Content = new List<BetaContentBlockParam> { new BetaTextBlockParam { Text = text } } }],
            OutputConfig = new BetaOutputConfig { Effort = Effort.Medium, Format = new BetaJsonOutputFormat { Schema = TemplateSchema } },
        };
        BetaMessage message;
        try
        {
            message = await credentials.Client().Beta.Messages.Create(parameters, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Writing settings with AI failed: {Error}", ex.Message);
            throw new CompanyException($"Claude couldn't be reached: {ex.Message}");
        }
        var cost = AiUsage.Cost(model, message.Usage.InputTokens, message.Usage.OutputTokens, message.Usage.CacheReadInputTokens ?? 0,
            message.Usage.CacheCreationInputTokens ?? 0);
        if (message.StopReason == "refusal") throw new CompanyException("Claude declined this request.");
        var json = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        try
        {
            return (JsonSerializer.Deserialize<TemplateAnswer>(json, Json) ?? throw new JsonException("empty"), cost);
        }
        catch (JsonException)
        {
            throw new CompanyException("Claude's answer couldn't be read. Try again.");
        }
    }

    public async Task<Result> FindAsync(string company, string? hint, CancellationToken ct)
    {
        if (credentials.Resolve().Key is null) throw new CompanyException("Add your Anthropic API key in Settings first.");
        var model = settings.Current.Model;
        var text = $"Company to find: {company.Trim()}" + (string.IsNullOrWhiteSpace(hint) ? "" : $"\nWhat I know about it: {hint.Trim()}");
        var parameters = new MessageCreateParams
        {
            Model = model, MaxTokens = 8000,
            System = new List<BetaTextBlockParam> { new() { Text = Prompt } },
            Messages = [new BetaUserMessageParam { Content = new List<BetaContentBlockParam> { new BetaTextBlockParam { Text = text } } }],
            Tools = [new BetaWebSearchTool20260318 { MaxUses = 5 }, new BetaWebFetchTool20260318 { MaxUses = 6 }],
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low, Format = new BetaJsonOutputFormat { Schema = Schema } },
        };

        BetaMessage message;
        try
        {
            message = await credentials.Client().Beta.Messages.Create(parameters, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Finding {Company} with AI failed: {Error}", company, ex.Message);
            throw new CompanyException($"Claude couldn't be reached: {ex.Message}");
        }

        var searches = message.Usage.ServerToolUse?.WebSearchRequests ?? 0;
        var cost = AiUsage.Cost(model, message.Usage.InputTokens, message.Usage.OutputTokens, message.Usage.CacheReadInputTokens ?? 0,
            message.Usage.CacheCreationInputTokens ?? 0) is { } c ? c + searches * 0.01 : (double?)null; // web search: $10 per 1,000

        if (message.StopReason == "refusal") throw new CompanyException("Claude declined this request.");
        if (message.StopReason == "pause_turn")
            throw new CompanyException("Claude needed more steps than allowed. Try again, or paste the careers page's URL and use Find the job board.");
        var json = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        CompanyLookup lookup;
        try
        {
            lookup = JsonSerializer.Deserialize<CompanyLookup>(json, Json) ?? throw new JsonException("empty");
        }
        catch (JsonException)
        {
            throw new CompanyException("Claude's answer couldn't be read. Try again.");
        }

        // Claude's URLs are only leads: each is recognized as a job board or read as a page, then checked.
        var candidates = new List<BoardCandidate>();
        foreach (var b in lookup.Boards.Take(4))
        {
            if (BoardFinder.ParseBoardUrl(b.Url, "ai") is { } direct) candidates.Add(direct);
            else candidates.AddRange((await finder.ScanPagesAsync(b.Url, ct)).Select(x => x with { Source = "ai" }));
        }
        if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(lookup.CareersUrl))
            candidates.AddRange((await finder.ScanPagesAsync(lookup.CareersUrl, ct)).Select(x => x with { Source = "ai" }));
        var checkedList = await finder.CheckAsync(company, BoardFinder.Distinct(candidates).Take(6).ToList(), ct);
        logger.LogInformation("Found {Company} with AI: {Boards} boards, {Working} working ({Searches} searches)", company,
            lookup.Boards.Count, checkedList.Count(x => x.Trial.Ok), searches);
        return new Result(lookup, checkedList, cost, model);
    }
}
