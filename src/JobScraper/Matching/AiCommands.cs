using Anthropic.Models.Beta.Messages;
using JobScraper.Jobs;

namespace JobScraper.Matching;

/// <summary>
/// Command-line front end for <see cref="AiRunner"/>.
/// <c>screen-titles</c>: rates job titles against your resume and context (cheap; many titles per request) to help you
/// build the short list. <c>analyze</c>: for each job marked in the ShortList column, fetches the full posting and asks
/// Claude for its details and the fit against your resume and context. Both write their columns into the jobs CSV.
/// </summary>
public static class AiCommands
{
    private sealed class ConsoleProgress(string unit) : IAiProgress
    {
        public void Log(string line) => Console.WriteLine($"  {line}");

        public void Report(int done, int total)
        {
            if (done > 0) Console.WriteLine($"  {done:N0} / {total:N0} {unit}");
        }
    }

    public static async Task<int> ScreenTitlesAsync(IServiceProvider sp, string[] args)
    {
        var runner = sp.GetRequiredService<AiRunner>();
        if (Open(runner) is not { } s) return 2;
        var plan = runner.PlanTitles(s, Filter(args), Flag(args, "--redo"), IntOpt(args, "--limit"));
        var e = plan.Estimate;

        PrintProfile(s);
        Console.WriteLine($"{plan.Titles.Count:N0} distinct titles to screen, in {plan.Batches.Count:N0} requests to {e.Model} (effort {e.Effort}).");
        if (plan.Earlier > 0 && !Flag(args, "--redo"))
            Console.WriteLine($"{plan.Earlier:N0} of them were screened against an earlier version of your resume or context; --only-new skips those.");
        if (Flag(args, "--show-request") && plan.Batches.Count > 0)
            return ShowRequest(sp.GetRequiredService<JobAi>().TitleRequest(s.Profile, plan.Batches[0]));
        if (Flag(args, "--dry-run"))
        {
            PrintEstimate(e);
            return 0;
        }

        var result = await runner.ScreenTitlesAsync(s, plan, new ConsoleProgress("titles screened"), CancellationToken.None);
        if (result.StoppedAfterFirstFailure || result.ApplyError is not null) return 1;
        var counts = AiRunner.TitleMatchCounts(s);
        Console.WriteLine($"TitleMatch in {Path.GetFileName(s.Csv)}: " +
                          string.Join(", ", new[] { "High", "Medium", "Low", "None" }.Select(m => $"{m} {counts.GetValueOrDefault(m):N0}")));
        return 0;
    }

    public static async Task<int> AnalyzeAsync(IServiceProvider sp, string[] args)
    {
        var runner = sp.GetRequiredService<AiRunner>();
        if (Open(runner) is not { } s) return 2;
        var postingsOnly = Flag(args, "--postings-only");
        var plan = runner.PlanAnalysis(s, Filter(args), Flag(args, "--redo") || postingsOnly, IntOpt(args, "--limit"));
        var e = plan.Estimate;

        PrintProfile(s);
        Console.WriteLine($"{plan.Candidates} jobs on the short list; {plan.Jobs.Count} to analyze with {e.Model} (effort {e.Effort}).");
        if (plan.Earlier > 0 && !Flag(args, "--redo") && !postingsOnly)
            Console.WriteLine($"{plan.Earlier} of them were analyzed against an earlier version of your resume or context; --only-new skips those.");
        if (plan.Candidates == 0)
            Console.WriteLine($"Mark jobs by typing anything (e.g. x) in the {CsvJobStore.ShortListColumn} column of {s.Csv}, or star them in the web UI, then run this again.");
        if (Flag(args, "--dry-run"))
        {
            foreach (var j in plan.Jobs.Take(25)) Console.WriteLine($"  {j.Site}: {j.Title}");
            if (plan.Jobs.Count > 25) Console.WriteLine($"  ... and {plan.Jobs.Count - 25} more");
            PrintEstimate(e);
            return 0;
        }
        if (Flag(args, "--show-request") && plan.Jobs.Count > 0)
        {
            var job = plan.Jobs[0];
            var posting = await sp.GetRequiredService<PostingFetcher>().FetchAsync(null, job, s.Options.MaxPostingChars, CancellationToken.None);
            return ShowRequest(sp.GetRequiredService<JobAi>().AnalysisRequest(s.Profile, job, posting));
        }
        if (postingsOnly)
        {
            await runner.CheckPostingsAsync(s, plan.Jobs, new ConsoleProgress("postings checked"), CancellationToken.None);
            return 0;
        }

        var result = await runner.AnalyzeAsync(s, plan, new ConsoleProgress("jobs analyzed"), CancellationToken.None);
        return result.StoppedAfterFirstFailure || result.ApplyError is not null ? 1 : 0;
    }

    private static AiSession? Open(AiRunner runner)
    {
        try
        {
            return runner.Open();
        }
        catch (AiSetupException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }
    }

    private static void PrintProfile(AiSession s) =>
        Console.WriteLine($"Resume: {s.Profile.Resume.FileName}; context: {s.Profile.Context?.FileName ?? "(none)"}");

    private static void PrintEstimate(AiEstimate e)
    {
        if (e.Requests == 0) return;
        Console.WriteLine(e.LowUsd is null
            ? $"No price on file for {e.Model}."
            : $"Rough estimate: ${e.LowUsd:0.00} to ${e.HighUsd:0.00} at list prices (the resume/context prefix of ~{e.PrefixTokens:N0} tokens " +
              "is cached; thinking tokens vary). Nothing was sent.");
    }

    /// <summary>Prints the request body that would be sent (PDF data shortened), without sending it.</summary>
    private static int ShowRequest(MessageCreateParams request)
    {
        var json = System.Text.RegularExpressions.Regex.Replace(request.ToString(),
            "\"data\":\\s*\"([A-Za-z0-9+/=]{40})[A-Za-z0-9+/=]+\"", "\"data\": \"$1...\"");
        Console.WriteLine(json);
        return 0;
    }

    private static AiFilter Filter(string[] args) => new(Opt(args, "--site"), IntOpt(args, "--days"), OnlyNew: Flag(args, "--only-new"));

    private static string? Opt(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int? IntOpt(string[] args, string name) => int.TryParse(Opt(args, name), out var v) ? v : null;

    private static bool Flag(string[] args, string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
}
