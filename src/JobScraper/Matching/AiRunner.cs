using JobScraper.Automation;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Templates;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace JobScraper.Matching;

/// <summary>Receives progress from an AI run: free-text lines and a done/total count.</summary>
public interface IAiProgress
{
    void Log(string line);
    void Report(int done, int total);
}

/// <summary>
/// Which rows an AI run considers. <see cref="Keys"/> picks specific jobs (by <see cref="AiJob.Key"/>). <see cref="OnlyNew"/>
/// skips jobs that already have a result from an earlier version of the resume or context.
/// </summary>
public sealed record AiFilter(string? Site = null, int? Days = null, IReadOnlyCollection<string>? Keys = null, bool OnlyNew = false);

/// <summary>What a run would send and roughly cost, before it starts.</summary>
public sealed record AiEstimate(string Model, string Effort, int Items, int Requests, double? LowUsd, double? HighUsd, int PrefixTokens);

/// <summary>
/// Titles to screen. <see cref="Earlier"/> of them have a TitleMatch from an earlier version of the resume or context.
/// <see cref="CachedBlank"/> rows have no TitleMatch yet but a title already screened: they only need the saved result.
/// </summary>
public sealed record TitlePlan(IReadOnlyList<string> Titles, IReadOnlyList<string[]> Batches, AiEstimate Estimate, int Earlier = 0,
    int CachedBlank = 0);

/// <summary>
/// Jobs to analyze; <see cref="Candidates"/> counts the selected jobs including ones already analyzed, and
/// <see cref="Earlier"/> the planned jobs that have an analysis from an earlier version of the resume or context.
/// </summary>
public sealed record AnalysisPlan(IReadOnlyList<AiJob> Jobs, int Candidates, AiEstimate Estimate, int Earlier = 0);

public sealed record AiRunResult(int Done, int Failed, bool StoppedAfterFirstFailure, bool Cancelled, string Usage, double? CostUsd, string? ApplyError);

/// <summary>Everything a run works with: settings, the database, the saved results and the resume/context profile.</summary>
public sealed record AiSession(AiOptions Options, JobDb Db, AiResults Results, CandidateProfile Profile);

/// <summary>An AI run cannot start (no resume); the message says what to do.</summary>
public sealed class AiSetupException(string message) : Exception(message);

/// <summary>
/// The AI features, shared by the command line (<c>screen-titles</c>, <c>analyze</c>) and the web UI: plan a run with a
/// cost estimate, run it with progress and cancellation, and write the results into the jobs table.
/// </summary>
public sealed class AiRunner(IServiceProvider services, AiSettings aiSettings, IOptions<ScraperOptions> scraperOptions,
    IHostEnvironment env, TemplateLoader loader, PostingFetcher fetcher, ProfileFiles profileFiles, JobDb db, JobEvents events, ILogger<AiRunner> logger)
{
    public const string FirstFailureHint =
        "Stopped after the first request failed. If it is about credentials: add or check your Anthropic API key under Settings (or run `ant auth login`) and try again.";

    /// <summary>Loads the profile. Throws <see cref="AiSetupException"/> when something is missing.</summary>
    public AiSession Open()
    {
        var o = aiSettings.Current;
        try
        {
            profileFiles.CaptureAll(); // so the version history has every resume and context that results were made with
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning("Could not copy the resume or context into the version history: {Error}", ex.Message);
        }
        try
        {
            var context = string.IsNullOrWhiteSpace(o.ContextPath) ? null : Resolve(o.ContextPath);
            return new AiSession(o, db, new AiResults(db), CandidateProfile.Load(Resolve(o.ResumePath), context));
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
        {
            throw new AiSetupException(ex.Message);
        }
    }

    /// <summary>Distinct titles not yet screened for this profile (newest jobs first), in request-sized batches.</summary>
    public TitlePlan PlanTitles(AiSession s, AiFilter filter, bool redo, int? limit)
    {
        var args = new List<(string, object?)> { ("$p", s.Profile.Hash) };
        var where = Select(filter, args);
        using var c = s.Db.Open();

        // A title with a TitleMatch in some job was screened before (if there's no result for this profile: against an earlier
        // version of the resume or context). A title with a blank TitleMatch in some job is still needed by "only new".
        var groups = new List<(string Title, bool Screened, bool Blank)>();
        using (var cmd = JobDb.Command(c, $"""
                   SELECT j.title, max(ifnull(j.title_match, '') <> ''), max(ifnull(j.title_match, '') = ''), max(j.first_seen_utc) AS seen
                   FROM jobs j
                   WHERE {where} AND trim(j.title) <> ''
                     AND ($redo OR NOT EXISTS (SELECT 1 FROM title_results t WHERE t.profile = $p AND t.norm_title = j.norm_title))
                   GROUP BY j.norm_title
                   ORDER BY seen DESC
                   """, null, [.. args, ("$redo", redo)]))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) groups.Add((r.GetString(0), r.GetInt64(1) == 1, r.GetInt64(2) == 1));

        var picked = groups.Where(g => !filter.OnlyNew || g.Blank).ToList();
        if (limit is { } l) picked = picked.Take(l).ToList();
        var titles = picked.Select(g => g.Title).ToList();
        var earlier = picked.Count(g => g.Screened);
        var cachedBlank = (int)JobDb.Count(c, $"""
            SELECT count(*) FROM jobs j WHERE {where} AND ifnull(j.title_match, '') = '' AND trim(j.title) <> ''
              AND EXISTS (SELECT 1 FROM title_results t WHERE t.profile = $p AND t.norm_title = j.norm_title)
            """, null, [.. args]);
        var batches = titles.Chunk(Math.Max(1, s.Options.TitleBatchSize)).ToList();

        // Calibrated on a real run (34,513 titles on Haiku 5.5, effort low): ~22 input and ~47 output tokens per title.
        var input = titles.Count == 0 ? 0 : titles.Sum(t => t.Length / 3 + 10) / batches.Count + 40;
        var output = titles.Count == 0 ? 0 : 38 * titles.Count / batches.Count;
        return new TitlePlan(titles, batches,
            Estimate(s, s.Options.TitleModel, s.Options.TitleEffort, titles.Count, batches.Count, input, output, thinkingFactor: 1.4), earlier,
            cachedBlank);
    }

    /// <summary>Short-listed jobs (or the jobs named in <see cref="AiFilter.Keys"/>) not yet analyzed for this profile.</summary>
    public AnalysisPlan PlanAnalysis(AiSession s, AiFilter filter, bool redo, int? limit)
    {
        var args = new List<(string, object?)> { ("$p", s.Profile.Hash) };
        var where = Select(filter, args) + (filter.Keys is null ? " AND j.shortlisted = 1" : "");
        using var c = s.Db.Open();
        var candidates = new List<(AiJob Job, bool Analyzed, bool HasResult)>();
        using (var cmd = JobDb.Command(c, $"""
                   SELECT j.site, j.job_id, j.title, j.company, j.location, j.department, j.url, j.analyzed_utc IS NOT NULL,
                          EXISTS (SELECT 1 FROM analyses a WHERE a.profile = $p AND a.job_key = j.job_key)
                   FROM jobs j WHERE {where} ORDER BY j.id
                   """, null, [.. args]))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                candidates.Add((new AiJob(r.GetString(0), JobDb.Str(r, 1), r.GetString(2), JobDb.Str(r, 3), JobDb.Str(r, 4), JobDb.Str(r, 5), JobDb.Str(r, 6)),
                    r.GetInt64(7) == 1, r.GetInt64(8) == 1));
        candidates = candidates.DistinctBy(x => x.Job.Key).ToList();
        var todo = candidates
            .Where(x => redo || !x.HasResult)
            .Where(x => !filter.OnlyNew || !x.Analyzed)
            .ToList();
        if (limit is { } l) todo = todo.Take(l).ToList();
        return new AnalysisPlan([.. todo.Select(x => x.Job)], candidates.Count,
            Estimate(s, s.Options.Model, s.Options.AnalysisEffort, todo.Count, todo.Count, inputPerRequest: 2500, outputPerRequest: 600, thinkingFactor: 3.0),
            todo.Count(x => x.Analyzed));
    }

    public async Task<AiRunResult> ScreenTitlesAsync(AiSession s, TitlePlan plan, IAiProgress progress, CancellationToken ct)
    {
        var ai = services.GetRequiredService<JobAi>(); // a fresh instance per run: its usage counters cover just this run
        var total = plan.Titles.Count;
        int done = 0, failed = 0;
        progress.Report(0, total);

        async ValueTask Screen(string[] batch, CancellationToken token)
        {
            try
            {
                var verdicts = await ai.ScreenTitlesAsync(s.Profile, batch, token);
                var records = new List<TitleRecord>();
                for (var i = 0; i < batch.Length; i++)
                    if (verdicts[i] is { } v)
                        records.Add(new TitleRecord(batch[i], s.Profile.Hash, s.Options.TitleModel, v.Match, v.Reason, DateTimeOffset.UtcNow));
                s.Results.Put(records);
                progress.Report(Interlocked.Add(ref done, batch.Length), total);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failed);
                progress.Log($"A batch of {batch.Length} titles failed: {ex.Message}");
            }
        }

        return await RunAsync(s, ai, plan.Batches, Screen, () => done, () => failed, progress, ct);
    }

    /// <summary>
    /// Analyzes the planned jobs. <paramref name="pastedPosting"/>: the posting text the user pasted (for a single job), used
    /// instead of fetching it. A job whose site keeps refusing (rate limits) isn't sent to Claude: it fails, to be run again.
    /// </summary>
    public async Task<AiRunResult> AnalyzeAsync(AiSession s, AnalysisPlan plan, IAiProgress progress, CancellationToken ct, string? pastedPosting = null)
    {
        var ai = services.GetRequiredService<JobAi>();
        var templates = Templates();
        var total = plan.Jobs.Count;
        int done = 0, failed = 0;
        progress.Report(0, total);

        async ValueTask Analyze(AiJob job, CancellationToken token)
        {
            try
            {
                // The description you pasted or edited, else the one saved for this job, else read from the site.
                var posting = !string.IsNullOrWhiteSpace(pastedPosting) ? PostingFetcher.Pasted(pastedPosting, s.Options.MaxPostingChars)
                    : s.Results.GetDescription(job.Key) is { } saved ? new PostingText(saved.Markdown, saved.Source.Length > 0 ? saved.Source : "saved", null)
                    : await fetcher.FetchAsync(templates.GetValueOrDefault(job.Site), job, s.Options.MaxPostingChars, token);
                if (posting.Text is { Length: > 0 } keep && (posting.Problem is null || posting.Source == "pasted"))
                    s.Results.SaveDescription(job.Key, keep, posting.Source); // what was analyzed, for next time
                if (posting.RateLimited)
                {
                    // Analyzing from the title alone would cost as much and say little: leave it for a later run.
                    Interlocked.Increment(ref failed);
                    progress.Log($"{job.Site}: {job.Title}: not analyzed: {posting.Problem}. Run it again later, or paste the description " +
                                 "with Analyze this job.");
                    return;
                }
                var result = await ai.AnalyzeAsync(s.Profile, job, posting, token);
                s.Results.Put(new AnalysisRecord(job.Key, s.Profile.Hash, s.Options.Model, result, posting.Source, posting.Problem, DateTimeOffset.UtcNow));
                var context = result.Context is { } c ? $"; context {c.Fit} ({c.Relevance})" : "";
                var note = posting.Problem is { } p ? $" [posting: {p}]" : "";
                progress.Log($"{job.Site}: {job.Title} - resume {result.Resume.Fit} ({result.Resume.Relevance}){context}{note}");
                progress.Report(Interlocked.Increment(ref done), total);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failed);
                progress.Log($"{job.Site}: {job.Title} failed: {ex.Message}");
            }
        }

        return await RunAsync(s, ai, plan.Jobs, Analyze, () => done, () => failed, progress, ct);
    }

    /// <summary>
    /// Runs the first item alone (it writes the prompt cache; if it fails, nothing else is tried), then the rest in parallel.
    /// Results are saved as each finishes; at the end, or on cancel, everything saved is written into the jobs table.
    /// </summary>
    private async Task<AiRunResult> RunAsync<T>(AiSession s, JobAi ai, IReadOnlyList<T> items, Func<T, CancellationToken, ValueTask> work,
        Func<int> done, Func<int> failed, IAiProgress progress, CancellationToken ct)
    {
        try
        {
            if (items.Count > 0)
            {
                await work(items[0], ct);
                if (failed() > 0)
                {
                    progress.Log(FirstFailureHint);
                    return new AiRunResult(done(), failed(), true, false, ai.Usage.Describe(), ai.Usage.TotalCost(), null);
                }
                await Parallel.ForEachAsync(items.Skip(1),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, s.Options.MaxConcurrency), CancellationToken = ct }, work);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            progress.Log("Stopped. Results finished so far are kept.");
            return Finish(s, ai, done(), failed(), cancelled: true, progress);
        }
        return Finish(s, ai, done(), failed(), cancelled: false, progress);
    }

    private AiRunResult Finish(AiSession s, JobAi ai, int done, int failed, bool cancelled, IAiProgress progress)
    {
        string? applyError = null;
        try
        {
            s.Results.Apply(s.Profile.Hash);
            progress.Log("Results written to the job list.");
            events.OnResultsWritten();
        }
        catch (SqliteException ex)
        {
            applyError = $"Could not write the results into the job list ({ex.Message}). They are saved; run again to write them in (no new AI calls).";
            progress.Log(applyError);
        }
        if (failed > 0) progress.Log($"{failed} failed; run again to retry just those.");
        var usage = ai.Usage.Describe();
        progress.Log(usage);
        return new AiRunResult(done, failed, false, cancelled, usage, ai.Usage.TotalCost(), applyError);
    }

    /// <summary>
    /// A job's description as Markdown, for the Analyze dialog: the one saved for it, or (when there's none, or
    /// <paramref name="refresh"/>) read from the site now and saved. No AI calls.
    /// </summary>
    public async Task<(PostingText Posting, string? SavedUtc)> DescriptionAsync(string jobKey, bool refresh, CancellationToken ct)
    {
        var results = new AiResults(db);
        if (!refresh && results.GetDescription(jobKey) is { } saved)
            return (new PostingText(saved.Markdown, saved.Source, null), saved.SavedUtc);
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT site, job_id, title, company, location, department, url FROM jobs WHERE job_key = $k ORDER BY id LIMIT 1",
            null, ("$k", jobKey));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (new PostingText(null, "", "that job isn't in the list"), null);
        var job = new AiJob(r.GetString(0), JobDb.Str(r, 1), r.GetString(2), JobDb.Str(r, 3), JobDb.Str(r, 4), JobDb.Str(r, 5), JobDb.Str(r, 6));
        var posting = await fetcher.FetchAsync(Templates().GetValueOrDefault(job.Site), job, aiSettings.Current.MaxPostingChars, ct);
        if (posting.Text is { Length: > 0 } text && !posting.RateLimited) results.SaveDescription(jobKey, text, posting.Source);
        return (posting, null); // read just now (savedUtc is only for a copy saved earlier)
    }

    /// <summary>Fetches the posting text of each planned job and reports what it got (no AI calls).</summary>
    public async Task CheckPostingsAsync(AiSession s, IReadOnlyList<AiJob> jobs, IAiProgress progress, CancellationToken ct)
    {
        var templates = Templates();
        await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (job, token) =>
        {
            var posting = await fetcher.FetchAsync(templates.GetValueOrDefault(job.Site), job, s.Options.MaxPostingChars, token);
            var preview = posting.Text is null ? "" : posting.Text[..Math.Min(160, posting.Text.Length)].ReplaceLineEndings(" ");
            progress.Log($"{(posting.Text is null ? "NONE" : "ok  ")} {job.Site}: {job.Title} ({posting.Text?.Length ?? 0:N0} chars)" +
                         $"{(posting.Problem is { } p ? $" - {p}" : "")}{(preview.Length > 0 ? $"\n       {preview}" : "")}");
        });
    }

    /// <summary>How many jobs have each TitleMatch.</summary>
    public static Dictionary<string, int> TitleMatchCounts(AiSession s)
    {
        using var c = s.Db.Open();
        using var cmd = JobDb.Command(c, "SELECT title_match, count(*) FROM jobs WHERE ifnull(title_match, '') <> '' GROUP BY title_match");
        using var r = cmd.ExecuteReader();
        var counts = new Dictionary<string, int>();
        while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
        return counts;
    }

    private static AiEstimate Estimate(AiSession s, string model, string effort, int items, int requests, int inputPerRequest,
        int outputPerRequest, double thinkingFactor)
    {
        var prefix = 700 + s.Profile.Resume.EstimatedTokens + (s.Profile.Context?.EstimatedTokens ?? 0);
        if (requests == 0) return new AiEstimate(model, effort, items, 0, 0, 0, prefix);
        var low = AiUsage.Cost(model, (long)requests * inputPerRequest, (long)requests * outputPerRequest, (long)(requests - 1) * prefix, prefix);
        var high = AiUsage.Cost(model, (long)requests * inputPerRequest, (long)(requests * outputPerRequest * thinkingFactor),
            (long)(requests - 1) * prefix, prefix);
        return new AiEstimate(model, effort, items, requests, low, high, prefix);
    }

    /// <summary>SQL condition on jobs (alias j) for the run's selection.</summary>
    private static string Select(AiFilter f, List<(string, object?)> args)
    {
        var parts = new List<string> { "1=1" };
        if (f.Site is { Length: > 0 } site)
        {
            parts.Add("j.site = $site COLLATE NOCASE");
            args.Add(("$site", site));
        }
        if (f.Days is { } days)
        {
            parts.Add("j.first_seen_utc >= $since");
            args.Add(("$since", JobDb.Stamp(DateTime.UtcNow.AddDays(-days))));
        }
        if (f.Keys is { } keys)
        {
            parts.Add("j.job_key IN (SELECT lower(value) FROM json_each($keys))");
            args.Add(("$keys", System.Text.Json.JsonSerializer.Serialize(keys)));
        }
        return string.Join(" AND ", parts);
    }

    private Dictionary<string, SiteTemplate> Templates()
    {
        var o = scraperOptions.Value;
        return loader.LoadConfigured(o, Resolve)
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    private string Resolve(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p));
}
