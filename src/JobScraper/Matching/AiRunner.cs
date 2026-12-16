using System.Globalization;
using JobScraper.Automation;
using JobScraper.Jobs;
using JobScraper.Templates;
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

/// <summary>Everything a run works with: settings, the jobs CSV, the result cache and the resume/context profile.</summary>
public sealed record AiSession(AiOptions Options, string Csv, AiResultCache Cache, CandidateProfile Profile);

/// <summary>An AI run cannot start (no CSV yet, no resume); the message says what to do.</summary>
public sealed class AiSetupException(string message) : Exception(message);

/// <summary>
/// The AI features, shared by the command line (<c>screen-titles</c>, <c>analyze</c>) and the web UI: plan a run with a
/// cost estimate, run it with progress and cancellation, and write the results into the jobs CSV.
/// </summary>
public sealed class AiRunner(IServiceProvider services, IOptions<AiOptions> aiOptions, IOptions<ScraperOptions> scraperOptions,
    IHostEnvironment env, TemplateLoader loader, PostingFetcher fetcher, ProfileFiles profileFiles, JobEvents events, ILogger<AiRunner> logger)
{
    public const string FirstFailureHint =
        "Stopped after the first request failed. If it is about credentials: run `ant auth login` (or set the ANTHROPIC_API_KEY environment variable) and try again.";

    /// <summary>Loads the profile and result cache. Throws <see cref="AiSetupException"/> when something is missing.</summary>
    public AiSession Open()
    {
        var o = aiOptions.Value;
        var csv = Resolve(scraperOptions.Value.OutputCsv);
        if (!File.Exists(csv)) throw new AiSetupException($"{csv} does not exist yet; run the scraper first.");
        var cache = new AiResultCache(Path.Combine(Path.GetDirectoryName(csv)!, "ai"));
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
            return new AiSession(o, csv, cache, CandidateProfile.Load(Resolve(o.ResumePath), context));
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
        {
            throw new AiSetupException(ex.Message);
        }
    }

    /// <summary>Distinct titles not yet screened for this profile (newest jobs first), in request-sized batches.</summary>
    public TitlePlan PlanTitles(AiSession s, AiFilter filter, bool redo, int? limit)
    {
        var table = CsvTable.Read(s.Csv);
        var rows = Select(table, table.Rows, filter).ToList();

        // A title with a TitleMatch in some row was screened before (if it's not cached for this profile: against an earlier
        // version of the resume or context). A title with a blank TitleMatch in some row is still needed by "only new".
        var screened = new HashSet<string>(StringComparer.Ordinal);
        var blank = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rows)
            (table.Get(r, "TitleMatch").Length > 0 ? screened : blank).Add(AiResultCache.NormalizeTitle(table.Get(r, "Title")));

        var titles = rows
            .OrderByDescending(r => table.Get(r, "FirstSeenUtc"), StringComparer.Ordinal)
            .Select(r => table.Get(r, "Title"))
            .Where(t => t.Trim().Length > 0)
            .DistinctBy(AiResultCache.NormalizeTitle)
            .Where(t => redo || s.Cache.GetTitle(s.Profile.Hash, t) is null)
            .Where(t => !filter.OnlyNew || blank.Contains(AiResultCache.NormalizeTitle(t)))
            .ToList();
        if (limit is { } l) titles = titles.Take(l).ToList();
        var earlier = titles.Count(t => screened.Contains(AiResultCache.NormalizeTitle(t)));
        var cachedBlank = rows.Count(r => table.Get(r, "TitleMatch").Length == 0 && table.Get(r, "Title").Trim().Length > 0
                                          && s.Cache.GetTitle(s.Profile.Hash, table.Get(r, "Title")) is not null);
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
        var table = CsvTable.Read(s.Csv);
        var rows = filter.Keys is null
            ? table.Rows.Where(r => IsShortListed(table.Get(r, CsvJobStore.ShortListColumn)))
            : table.Rows;
        var candidates = Select(table, rows, filter)
            .Select(r => (Job: AiJob.FromRow(table, r), Analyzed: table.Get(r, "AnalyzedUtc").Length > 0))
            .DistinctBy(c => c.Job.Key).ToList();
        var todo = candidates
            .Where(c => redo || s.Cache.GetAnalysis(s.Profile.Hash, c.Job.Key) is null)
            .Where(c => !filter.OnlyNew || !c.Analyzed)
            .ToList();
        if (limit is { } l) todo = todo.Take(l).ToList();
        return new AnalysisPlan([.. todo.Select(c => c.Job)], candidates.Count,
            Estimate(s, s.Options.Model, s.Options.AnalysisEffort, todo.Count, todo.Count, inputPerRequest: 2500, outputPerRequest: 600, thinkingFactor: 3.0),
            todo.Count(c => c.Analyzed));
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
                for (var i = 0; i < batch.Length; i++)
                    if (verdicts[i] is { } v)
                        s.Cache.Put(new TitleRecord(batch[i], s.Profile.Hash, s.Options.TitleModel, v.Match, v.Reason, DateTimeOffset.UtcNow));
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

    public async Task<AiRunResult> AnalyzeAsync(AiSession s, AnalysisPlan plan, IAiProgress progress, CancellationToken ct)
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
                var posting = await fetcher.FetchAsync(templates.GetValueOrDefault(job.Site), job, s.Options.MaxPostingChars, token);
                var result = await ai.AnalyzeAsync(s.Profile, job, posting, token);
                s.Cache.Put(new AnalysisRecord(job.Key, s.Profile.Hash, s.Options.Model, result, posting.Source, posting.Problem, DateTimeOffset.UtcNow));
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
    /// Results are saved as each finishes; at the end, or on cancel, everything saved is written into the CSV.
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
            Apply(s.Csv, s.Cache, s.Profile.Hash);
            progress.Log($"Results written to {s.Csv}");
            events.OnResultsWritten();
        }
        catch (IOException ex)
        {
            applyError = $"Could not write the results into {Path.GetFileName(s.Csv)} ({ex.Message}). Is it open in Excel? " +
                         "They are saved; close the file and run again to write them in (no new AI calls).";
            progress.Log(applyError);
        }
        if (failed > 0) progress.Log($"{failed} failed; run again to retry just those.");
        var usage = ai.Usage.Describe();
        progress.Log(usage);
        return new AiRunResult(done, failed, false, cancelled, usage, ai.Usage.TotalCost(), applyError);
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

    /// <summary>How many rows have each TitleMatch for this profile.</summary>
    public static Dictionary<string, int> TitleMatchCounts(AiSession s)
    {
        var table = CsvTable.Read(s.Csv);
        return table.Rows.Select(r => s.Cache.GetTitle(s.Profile.Hash, table.Get(r, "Title"))?.Match)
            .Where(m => m is not null).GroupBy(m => m!).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>A ShortList cell counts when it holds anything other than blank, n, no, 0, false or -.</summary>
    public static bool IsShortListed(string value) =>
        value.Trim().ToLowerInvariant() is not ("" or "n" or "no" or "0" or "false" or "-");

    /// <summary>Writes every cached result for the profile into the CSV's AI columns (under the CSV lock). Throws IOException.</summary>
    public static void Apply(string csv, AiResultCache cache, string profile)
    {
        using (CsvLock.Acquire(csv))
        {
            var table = CsvTable.Read(csv);
            table.EnsureColumns(CsvJobStore.AllColumns);
            foreach (var row in table.Rows)
            {
                if (cache.GetTitle(profile, table.Get(row, "Title")) is { } t)
                {
                    table.Set(row, "TitleMatch", t.Match);
                    table.Set(row, "TitleReason", t.Reason);
                }
                if (cache.GetAnalysis(profile, AiJob.FromRow(table, row).Key) is { } a)
                {
                    var r = a.Result;
                    table.Set(row, "ResumeFit", r.Resume.Fit.ToString(CultureInfo.InvariantCulture));
                    table.Set(row, "ResumeRelevance", r.Resume.Relevance);
                    table.Set(row, "ResumeRationale", r.Resume.Rationale);
                    table.Set(row, "ContextFit", r.Context?.Fit.ToString(CultureInfo.InvariantCulture));
                    table.Set(row, "ContextRelevance", r.Context?.Relevance);
                    table.Set(row, "ContextRationale", r.Context?.Rationale);
                    table.Set(row, "Summary", r.Summary);
                    table.Set(row, "Seniority", r.Seniority);
                    table.Set(row, "WorkMode", r.WorkMode);
                    table.Set(row, "Salary", r.Salary);
                    table.Set(row, "KeyRequirements", string.Join("; ", r.KeyRequirements));
                    table.Set(row, "AnalyzedUtc", a.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                }
            }
            table.WriteAtomically(csv);
        }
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

    private static IEnumerable<string[]> Select(CsvTable table, IEnumerable<string[]> rows, AiFilter f)
    {
        if (f.Site is { Length: > 0 } site)
            rows = rows.Where(r => table.Get(r, "Site").Equals(site, StringComparison.OrdinalIgnoreCase));
        if (f.Days is { } days)
        {
            var since = DateTimeOffset.UtcNow.AddDays(-days);
            rows = rows.Where(r => DateTimeOffset.TryParse(table.Get(r, "FirstSeenUtc"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var seen) && seen >= since);
        }
        if (f.Keys is { } keys)
        {
            var wanted = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(r => wanted.Contains(AiJob.FromRow(table, r).Key));
        }
        return rows;
    }

    private Dictionary<string, SiteTemplate> Templates()
    {
        var o = scraperOptions.Value;
        return loader.LoadAll(Resolve(o.SitesDirectory), Resolve(o.PresetsDirectory))
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    private string Resolve(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p));
}
