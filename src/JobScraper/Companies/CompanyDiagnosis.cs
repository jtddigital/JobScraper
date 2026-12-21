using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobScraper.Templates;

namespace JobScraper.Companies;

/// <summary>A way of reading the company's jobs, as tried, and whether it's already set up.</summary>
public sealed record DiagnosedCandidate(BoardCandidate Candidate, TrialResult Trial, JsonObject Site, string? AlreadyAs);

/// <summary>What a look at a careers page found, step by step, and what was done about it.</summary>
public sealed record DiagnosisReport(
    string Url, string? FinalUrl, string Company, string? Title, string? Builder,
    List<string> Steps, List<string> Notes, List<DiagnosedCandidate> Candidates,
    int? Recommended, string Verdict, string Outcome, string? Added, double? AiCostUsd, string? AiExplanation);

/// <summary>
/// Looks into a company's careers page the way a person would and adds the company when the answer is clear: reads the
/// page (and where a script sends it), notes what it's built with and anything that matters (jobs shown only after
/// cookies are accepted, "no openings right now", job data written into its script), finds the job boards it embeds or
/// links to, tries each one, checks whether it's already set up, and, when no known platform works, can have Claude write
/// settings from the page (tried the same way). A board found on the company's own page that works and lists jobs is
/// added; anything less certain is left for the user to choose.
/// </summary>
public sealed partial class CompanyDiagnosis(BoardFinder finder, SiteCatalog catalog, CompanyAi ai, ILogger<CompanyDiagnosis> logger)
{
    public async Task<DiagnosisReport> DiagnoseAsync(string url, string? company, bool useAi, bool add, CancellationToken ct)
    {
        url = url.Trim();
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var start) || start.Scheme is not ("http" or "https"))
            throw new CompanyException("Enter the address of the careers page, like https://acme.com/careers.");

        var steps = new List<string>();
        var notes = new List<string>();
        var found = new List<BoardCandidate>();
        string? title = null, builder = null, siteName = null, aiExplanation = null;
        double? aiCost = null;
        Uri? final = null;
        string? html = null;

        // 1. The URL itself may be a job board.
        if (BoardFinder.ParseBoardUrl(url) is { } direct)
        {
            found.Add(direct with { Evidence = $"the address is {A(PresetName(direct.Preset))} job board" });
            steps.Add($"The address is {A(PresetName(direct.Preset))} job board.");
        }

        // 2. Read the page (and follow a script that only sends you elsewhere).
        var read = await finder.ReadPageAsync(start, ct);
        if (read.Html is null)
            steps.Add($"Couldn't read {start}: {read.Error}.");
        else
        {
            final = read.FinalUrl ?? start;
            html = read.Html;
            steps.Add($"Read {final} ({read.Status}, {html.Length / 1024.0:0} KB).");
            if (BoardFinder.ScriptRedirect(final, html) is { } moved)
            {
                var next = await finder.ReadPageAsync(moved, ct);
                steps.Add(next.Html is null ? $"The page sends you on to {moved}, which couldn't be read: {next.Error}." : $"The page sends you on to {moved}; read that.");
                if (next.Html is not null) (final, html) = (next.FinalUrl ?? moved, next.Html);
            }

            title = Title(html);
            siteName = Meta(html, "og:site_name");
            builder = Builder(html);
            if (builder is not null) steps.Add($"It's a {builder} page{(title is null ? "" : $" titled “{title}”")}.");
            notes.AddRange(PageNotes(html));

            var onPage = BoardFinder.FromPage(final, html).Where(c => !found.Any(f => SameBoard(f, c))).ToList();
            found.AddRange(onPage);
            foreach (var c in onPage) steps.Add($"Found {A(PresetName(c.Preset))} job board: {c.Evidence}.");

            // 3. Nothing on the page itself: its job pages on the same site (a "careers" page that links to an "openings" page).
            if (found.Count == 0)
            {
                foreach (var link in JobLinks(final, html).Take(3))
                {
                    var sub = await finder.ReadPageAsync(link, ct);
                    if (sub.Html is null) continue;
                    var more = BoardFinder.FromPage(sub.FinalUrl ?? link, sub.Html).Where(c => !found.Any(f => SameBoard(f, c))).ToList();
                    foreach (var c in more) steps.Add($"Found {A(PresetName(c.Preset))} job board on {link}: {c.Evidence}.");
                    found.AddRange(more.Select(c => c with { Evidence = $"{c.Evidence}, on {link.AbsolutePath}" }));
                    if (found.Count > 0) break;
                }
            }
            if (found.Count == 0) steps.Add("No known job platform on the page.");
        }

        company = (company ?? "").Trim();
        if (company.Length == 0) company = GuessCompany(siteName, title, final ?? start, html is null ? null : LogoName(html));

        // 4. Try each one, and see whether it's already set up.
        var snapshot = catalog.Load();
        var tried = await finder.CheckAsync(company, BoardFinder.Distinct(found).Take(6).ToList(), ct);
        var candidates = tried.Select(t => Diagnosed(company, t, snapshot)).ToList();
        foreach (var c in candidates) steps.Add(TrialStep(c));

        // 5. Nothing works: Claude writes settings from the page (once more with the error if the first don't work).
        if (!candidates.Any(c => c.Trial.Ok) && html is not null && useAi)
        {
            var material = Material(final!, html, company);
            string? feedback = null;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                steps.Add(attempt == 1 ? "Asked Claude to work out how to read the page." : "Asked Claude to correct its settings.");
                CompanyAi.TemplateAnswer answer;
                try
                {
                    var (a, cost) = await ai.WriteTemplateAsync(material, feedback, ct);
                    answer = a;
                    aiCost = (aiCost ?? 0) + (cost ?? 0);
                }
                catch (CompanyException ex)
                {
                    steps.Add(ex.Message);
                    break;
                }
                aiExplanation = answer.Explanation;
                if (!answer.Possible || string.IsNullOrWhiteSpace(answer.Template))
                {
                    steps.Add($"Claude: {answer.Explanation}");
                    break;
                }
                JsonObject template;
                try
                {
                    template = TemplateLoader.ParseSiteObject(answer.Template);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
                {
                    feedback = $"{answer.Template}\nIt isn't valid JSON: {ex.Message}";
                    steps.Add("Its settings weren't valid JSON.");
                    continue;
                }
                var candidate = new BoardCandidate(template["preset"]?.GetValue<string>() ?? (template["type"]?.GetValue<string>() ?? "custom"),
                    [], "ai-template", final!.ToString(), "settings Claude wrote from the page: " + answer.Explanation) { Template = template };
                var check = (await finder.CheckAsync(company, [candidate], ct))[0];
                var diagnosed = Diagnosed(company, check, snapshot);
                candidates.Add(diagnosed);
                steps.Add(TrialStep(diagnosed));
                if (check.Trial.Ok) break;
                feedback = $"{answer.Template}\nTrying it: {check.Trial.Error}";
            }
        }
        else if (!candidates.Any(c => c.Trial.Ok) && html is not null)
            steps.Add("Didn't ask Claude to work out the page (turned off).");

        // 6. Decide: add it when it's clear-cut, otherwise leave the choice.
        var (recommended, verdict, canAdd) = Decide(candidates, company, snapshot, notes);
        string? added = null;
        var outcome = canAdd ? "ready" : recommended is null ? "none" : "choose";
        if (add && canAdd && recommended is { } r)
        {
            try
            {
                var saved = catalog.Save(candidates[r].Site, null);
                catalog.RequestRun(saved.Name);
                added = saved.Name;
                outcome = "added";
                verdict = $"Added “{saved.Name}”: {verdict} It's checked for jobs within a minute.";
                steps.Add($"Added it as “{saved.Name}”.");
            }
            catch (CompanyException ex)
            {
                outcome = "choose";
                verdict = $"Not added: {ex.Message}";
            }
        }
        if (candidates.Any(c => c.AlreadyAs is not null) && outcome != "added")
            outcome = recommended is not null && candidates[recommended.Value].AlreadyAs is not null ? "exists" : outcome;
        logger.LogInformation("Diagnosed {Url}: {Outcome} ({Candidates} candidates)", url, outcome, candidates.Count);
        return new DiagnosisReport(url, final?.ToString(), company, title, builder, steps, notes, candidates, recommended, verdict, outcome, added, aiCost, aiExplanation);
    }

    private static DiagnosedCandidate Diagnosed(string company, CheckedCandidate c, CatalogSnapshot snapshot)
    {
        var site = BoardFinder.SiteObject(company, c.Candidate);
        // Found on the company's own careers page: that page is its careers link (the platform's board page otherwise).
        if (c.Candidate.Source is "page" or "ai-template" && c.Candidate.Url is { } page) site["careersUrl"] = page;
        string? already = null;
        try
        {
            var url = TemplateLoader.Resolve(site, snapshot.Presets, "(diagnosis)").Request.Url;
            already = snapshot.Entries.FirstOrDefault(e => e.Template is { } t && string.Equals(t.Request.Url, url, StringComparison.OrdinalIgnoreCase))?.Name;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
        {
            // Settings that don't resolve can't match anything; the trial says what's wrong.
        }
        return new DiagnosedCandidate(c.Candidate, c.Trial, site, already);
    }

    private static string TrialStep(DiagnosedCandidate c)
    {
        var what = c.Candidate.Template is not null ? "Claude's settings" : $"the {PresetName(c.Candidate.Preset)} board";
        var result = !c.Trial.Ok ? $"didn't work ({c.Trial.Error})"
            : c.Trial.Jobs == 0 ? "worked, but it lists no jobs right now"
            : $"worked: {(c.Trial.Complete ? "" : "at least ")}{c.Trial.Jobs} jobs";
        return $"Tried {what}: {result}." + (c.AlreadyAs is not null ? $" It's already set up as “{c.AlreadyAs}”." : "");
    }

    /// <summary>Which candidate to use, what to tell the user, and whether it's certain enough to add without asking.</summary>
    private static (int? Recommended, string Verdict, bool CanAdd) Decide(List<DiagnosedCandidate> list, string company, CatalogSnapshot snapshot, List<string> notes)
    {
        var working = list.Select((c, i) => (c, i)).Where(x => x.c.Trial.Ok).ToList();
        if (working.Count == 0)
            return (null, list.Count == 0
                ? "No way to read this page's jobs was found." + (notes.Count > 0 ? " See the notes below." : " Try the page that actually lists the jobs, or set it up by hand.")
                : "The job boards found didn't work when tried (details below).", false);

        var existing = working.FirstOrDefault(x => x.c.AlreadyAs is not null);
        if (existing.c is not null)
            return (existing.i, $"It's already set up as “{existing.c.AlreadyAs}”: nothing to add.", false);

        // From the company's own page (or the address given), working, with jobs: clear-cut. Guessed boards never are.
        var trusted = working.Where(x => x.c.Candidate.Source is "url" or "page" or "ai-template").ToList();
        var withJobs = trusted.Where(x => x.c.Trial.Jobs > 0).ToList();
        if (withJobs.Count == 1 || withJobs.Select(x => x.c.Trial.Jobs).Distinct().Count() == 1 && withJobs.Count > 0)
        {
            var (c, i) = withJobs[0];
            if (snapshot.Find(company) is not null)
                return (i, $"It works ({c.Trial.Jobs} jobs), but there's already a company named “{company}”. Change the name to add it.", false);
            var how = c.Candidate.Template is not null ? "settings written from the page" : $"its {PresetName(c.Candidate.Preset)} job board, {c.Candidate.Evidence},";
            return (i, $"{company} can be read through {how}, which lists {(c.Trial.Complete ? "" : "at least ")}{c.Trial.Jobs} jobs.", true);
        }
        if (withJobs.Count > 1)
            return (withJobs[0].i, "More than one job board works; pick the right one below.", false);
        var empty = (trusted.Count > 0 ? trusted : working)[0];
        return (empty.i, empty.c.Candidate.Source == "guess"
            ? $"A board with a guessed name works, but it may belong to another company; check before adding it."
            : $"It works, but lists no jobs right now, so it can't be confirmed it's the right list. Add it if it is.", false);
    }

    // ---------- reading the page ----------

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();

    private static string? Title(string html) =>
        TitleTag().Match(html) is { Success: true } m && Clean(m.Groups[1].Value) is { Length: > 0 } t ? t : null;

    private static string? Meta(string html, string property)
    {
        var m = Regex.Match(html, $@"<meta[^>]+(?:property|name)\s*=\s*[""']{Regex.Escape(property)}[""'][^>]*content\s*=\s*[""']([^""']+)", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(html, $@"<meta[^>]+content\s*=\s*[""']([^""']+)[""'][^>]*(?:property|name)\s*=\s*[""']{Regex.Escape(property)}[""']", RegexOptions.IgnoreCase);
        return m.Success ? Clean(m.Groups[1].Value) : null;
    }

    private static string Clean(string s) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", " ")), @"\s+", " ").Trim();

    public static string? Builder(string html)
    {
        if (Regex.IsMatch(html, @"wp-content/|wp-json|wp-includes", RegexOptions.IgnoreCase)) return "WordPress";
        if (Regex.IsMatch(html, @"js\.hs-scripts\.com|/hs/hsstatic|hubspot", RegexOptions.IgnoreCase)) return "HubSpot";
        if (Regex.IsMatch(html, @"static\.wixstatic\.com|wix\.com", RegexOptions.IgnoreCase)) return "Wix";
        if (Regex.IsMatch(html, @"squarespace", RegexOptions.IgnoreCase)) return "Squarespace";
        if (Regex.IsMatch(html, @"webflow", RegexOptions.IgnoreCase)) return "Webflow";
        if (Regex.IsMatch(html, @"Drupal|/sites/default/files", RegexOptions.None)) return "Drupal";
        if (html.Contains("__NEXT_DATA__", StringComparison.Ordinal)) return "Next.js";
        return null;
    }

    /// <summary>Things about the page that matter for reading its jobs.</summary>
    public static List<string> PageNotes(string html)
    {
        var notes = new List<string>();
        var text = Clean(Regex.Replace(html, @"<(script|style|noscript)\b.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase));
        if (Regex.IsMatch(text, @"allow (functional |marketing |all )?cookies|accept (functional |all )?cookies to (view|see)|enable cookies to (view|see)", RegexOptions.IgnoreCase))
            notes.Add("The page shows its job list only after you accept cookies in a browser. JobScraper reads the job board directly, so that doesn't get in the way.");
        if (Regex.IsMatch(text, @"no (current |open )*(positions|openings|vacancies|opportunities|jobs) (are )?(available|at this time|right now|currently)|not currently hiring|there are (currently )?no (open )?(positions|openings|jobs)", RegexOptions.IgnoreCase))
            notes.Add("The page says there are no openings right now.");
        var postings = Regex.Matches(html, @"""@type""\s*:\s*""JobPosting""").Count;
        if (postings > 0) notes.Add($"The page carries structured data (schema.org) for {postings} job posting{(postings == 1 ? "" : "s")}.");
        var scriptTitles = Regex.Matches(html, @"<script\b[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
            .Sum(m => Regex.Matches(m.Groups[1].Value, @"\btitle\s*:\s*[""']").Count);
        if (scriptTitles >= 1) notes.Add($"The page's code holds a list of {scriptTitles} entr{(scriptTitles == 1 ? "y" : "ies")} with titles, which may be its job list written into the page.");
        var listing = Regex.Match(html, @"\.values\[[^\]]*\]\s*=\s*\[\s*\]", RegexOptions.None);
        if (listing.Success) notes.Add("The page's job list (in its code) is empty right now.");
        return notes;
    }

    /// <summary>Links on the same site that look like job pages, most likely first.</summary>
    private static IEnumerable<Uri> JobLinks(Uri page, string html) =>
        Regex.Matches(html, @"href\s*=\s*[""']([^""'#]+)[""']", RegexOptions.IgnoreCase)
            .Select(m => Uri.TryCreate(page, WebUtility.HtmlDecode(m.Groups[1].Value), out var u) ? u : null)
            .Where(u => u is not null && u.Scheme is "http" or "https" && u.Host.Equals(page.Host, StringComparison.OrdinalIgnoreCase) &&
                        u.GetLeftPart(UriPartial.Path) != page.GetLeftPart(UriPartial.Path) &&
                        Regex.IsMatch(u.AbsolutePath, @"job|opening|position|vacanc|career|join", RegexOptions.IgnoreCase))
            .Select(u => u!).DistinctBy(u => u.GetLeftPart(UriPartial.Path));

    /// <summary>"Careers at Elevar Therapeutics | Remote Oncology Jobs" gives Elevar Therapeutics.</summary>
    public static string GuessCompany(string? siteName, string? title, Uri page, string? logoName = null)
    {
        if (siteName is { Length: > 1 and < 60 }) return siteName;
        if (title is not null)
        {
            foreach (var part in title.Split(['|', '–', '—', '·', ':'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(part, @"^(?:careers|jobs|work|working)\s+(?:at|with)\s+(.+)$", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.Trim();
                m = Regex.Match(part, @"^(.+?)\s+(?:careers|jobs|job openings|open positions)$", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            var rest = title.Split(['|', '–', '—', '-', '·'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !Regex.IsMatch(p, @"career|job|join|opening|position|home", RegexOptions.IgnoreCase)).ToList();
            if (rest.Count > 0 && rest[0].Length < 60) return rest[0];
        }
        if (logoName is { Length: > 1 and < 60 }) return logoName;
        var label = page.Host.Split('.').Reverse().Skip(1).FirstOrDefault() ?? page.Host;
        return char.ToUpperInvariant(label[0]) + label[1..];
    }

    /// <summary>The company's name from its logo's alt text ("Isto Biologics logo"), if the page has one.</summary>
    public static string? LogoName(string html) =>
        Regex.Match(html, @"<img\b[^>]*\balt\s*=\s*[""']([^""']{2,60}?)\s+logo[""']", RegexOptions.IgnoreCase) is { Success: true } m ? Clean(m.Groups[1].Value) : null;

    private static string A(string word) => ("aeiouAEIOU".Contains(word[0]) || word.StartsWith("iC", StringComparison.Ordinal) ? "an " : "a ") + word;

    /// <summary>What Claude is given: the page's address, title, embedded frames, links, script data and text, trimmed.</summary>
    private static string Material(Uri page, string html, string company)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page to read jobs from: {page}");
        sb.AppendLine($"Company: {company}");
        if (Title(html) is { } t) sb.AppendLine($"Title: {t}");
        foreach (Match m in Regex.Matches(html, @"<iframe\b[^>]*>", RegexOptions.IgnoreCase).Take(10)) sb.AppendLine($"Iframe: {m.Value}");
        sb.AppendLine("\nLinks (text -> href):");
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*?\bhref\s*=\s*[""']([^""'#]+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline).Take(150))
            sb.AppendLine($"  {Clean(m.Groups[2].Value)} -> {m.Groups[1].Value}");
        var budget = 24_000;
        sb.AppendLine("\nScripts with data (trimmed):");
        foreach (Match m in Regex.Matches(html, @"<script\b([^>]*)>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var body = m.Groups[2].Value.Trim();
            if (body.Length < 40 || !Regex.IsMatch(body, @"job|title|position|opening|posting|listing|career", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(body, @"googletagmanager|gtag\(|fbq\(|hotjar|cookieyes", RegexOptions.IgnoreCase) && body.Length < 2000) continue;
            var piece = body.Length > 6000 ? body[..6000] + " …" : body;
            if (piece.Length > budget) break;
            budget -= piece.Length;
            sb.AppendLine($"<script{m.Groups[1].Value}>{piece}</script>");
        }
        var text = Clean(Regex.Replace(html, @"<(script|style|noscript|svg)\b.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase));
        sb.AppendLine("\nVisible text (trimmed):");
        sb.AppendLine(text.Length > 6000 ? text[..6000] + " …" : text);
        return sb.ToString();
    }

    private static bool SameBoard(BoardCandidate a, BoardCandidate b) =>
        a.Preset == b.Preset && a.Vars.Count == b.Vars.Count &&
        a.Vars.All(kv => b.Vars.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.OrdinalIgnoreCase));

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["greenhouse"] = "Greenhouse", ["lever"] = "Lever", ["ashby"] = "Ashby", ["workday"] = "Workday", ["smartrecruiters"] = "SmartRecruiters",
        ["workable"] = "Workable", ["bamboohr"] = "BambooHR", ["jobvite"] = "Jobvite", ["rippling"] = "Rippling", ["paylocity"] = "Paylocity",
        ["ukg"] = "UKG", ["oracle"] = "Oracle", ["phenom"] = "Phenom", ["eightfold"] = "Eightfold", ["successfactors"] = "SuccessFactors",
        ["radancy"] = "Radancy", ["teamtailor"] = "Teamtailor", ["icims"] = "iCIMS", ["icims-site"] = "iCIMS",
    };

    public static string PresetName(string preset) => Names.TryGetValue(preset, out var n) ? n : preset;
}
