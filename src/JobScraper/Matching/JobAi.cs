using System.Collections.Concurrent;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace JobScraper.Matching;

public sealed record TitleVerdict(string Match, string Reason);

public sealed record Judgement(int Fit, string Relevance, string Rationale);

/// <summary>What the analysis returns for one posting (property names match the JSON schema, snake_case).</summary>
public sealed record PostingAnalysis(
    string Summary, string Seniority, string WorkMode, string Salary, List<string> KeyRequirements, Judgement Resume, Judgement? Context,
    int? SalaryEstimate = null);

/// <summary>Claude declined (stop_reason "refusal") even after the server-side fallback.</summary>
public sealed class AiRefusalException(string? category, string? explanation)
    : Exception($"Claude declined this request ({category ?? "no category"}): {explanation}");

/// <summary>
/// The two AI calls: title-only screening (many titles per request) and full posting analysis (one job per request).
/// Both send the cached resume/context prefix first and ask for JSON that must match a schema (structured outputs).
/// </summary>
public sealed class JobAi(AiSettings settings, AnthropicCredentials credentials)
{
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    private readonly AiOptions _o = settings.Current;

    public AiUsage Usage { get; } = new();

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };

    public MessageCreateParams TitleRequest(CandidateProfile profile, IReadOnlyList<string> titles)
    {
        var listing = string.Join("\n", titles.Select((t, i) => $"{i + 1}. {t}"));
        var blocks = profile.PrefixBlocks();
        blocks.Add(new BetaTextBlockParam { Text = $"Job titles to screen:\n{listing}" });
        return Request(_o.TitleModel, _o.TitleEffort, AiPrompts.TitleScreen, blocks, AiPrompts.TitleSchema);
    }

    /// <summary>Screens up to a batch of titles. Returns a verdict per input title (null when the model skipped one).</summary>
    public async Task<IReadOnlyList<TitleVerdict?>> ScreenTitlesAsync(CandidateProfile profile, IReadOnlyList<string> titles, CancellationToken ct)
    {
        var text = await SendAsync(TitleRequest(profile, titles), ct);
        using var doc = JsonDocument.Parse(text);
        var verdicts = new TitleVerdict?[titles.Count];
        foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            var id = r.GetProperty("id").GetInt32();
            if (id >= 1 && id <= titles.Count)
                verdicts[id - 1] = new TitleVerdict(r.GetProperty("match").GetString() ?? "", r.GetProperty("reason").GetString() ?? "");
        }
        return verdicts;
    }

    /// <summary>Extracts details from one posting and judges fit against the resume and (when given) the context file.</summary>
    public async Task<PostingAnalysis> AnalyzeAsync(CandidateProfile profile, AiJob job, PostingText posting, CancellationToken ct)
    {
        var text = await SendAsync(AnalysisRequest(profile, job, posting), ct);
        return JsonSerializer.Deserialize<PostingAnalysis>(text, Json) ?? throw new JsonException("Empty analysis.");
    }

    public MessageCreateParams AnalysisRequest(CandidateProfile profile, AiJob job, PostingText posting)
    {
        var postingText = posting.Text ?? $"(The posting text could not be retrieved: {posting.Problem}.)";
        var blocks = profile.PrefixBlocks();
        blocks.Add(new BetaTextBlockParam
        {
            Text = $"""
                    Job title: {job.Title}
                    Company: {job.Company}
                    Location: {job.Location}
                    Department: {job.Department}
                    URL: {job.Url}

                    <posting>
                    {postingText}
                    </posting>
                    """,
        });

        var schema = profile.Context is null ? AiPrompts.AnalysisSchemaWithoutContext : AiPrompts.AnalysisSchema;
        return Request(_o.Model, _o.AnalysisEffort, AiPrompts.Analysis, blocks, schema);
    }

    private static MessageCreateParams Request(string model, string effort, string system, List<BetaContentBlockParam> blocks,
        IReadOnlyDictionary<string, JsonElement> schema)
    {
        var systemBlocks = new List<BetaTextBlockParam> { new() { Text = system } };
        List<BetaMessageParam> messages = [new BetaUserMessageParam { Content = blocks }];
        var output = new BetaOutputConfig { Effort = ParseEffort(effort), Format = new BetaJsonOutputFormat { Schema = schema.ToDictionary() } };

        // If a safety classifier declines, the server re-serves the request with its recommended fallback model
        // (supported on the Opus/Sonnet/Fable models; Haiku has no server-side fallback).
        return SupportsServerFallback(model)
            ? new MessageCreateParams
            {
                Model = model, MaxTokens = 16000, System = systemBlocks, Messages = messages, OutputConfig = output,
                Betas = [FallbackBeta], Fallbacks = new Default(),
            }
            : new MessageCreateParams { Model = model, MaxTokens = 16000, System = systemBlocks, Messages = messages, OutputConfig = output };
    }

    private async Task<string> SendAsync(MessageCreateParams parameters, CancellationToken ct)
    {
        var model = (parameters.Model.ToString() ?? "").Trim('"'); // ToString() gives the JSON form, quotes included
        // The client comes from the key in use now (Settings, Home Assistant option, ANTHROPIC_API_KEY or `ant auth login`),
        // so a new key applies to the next request.
        var message = await credentials.Client().Beta.Messages.Create(parameters, cancellationToken: ct);
        Usage.Add(model, message.Usage);

        if (message.StopReason == "refusal")
            throw new AiRefusalException(message.StopDetails?.Category?.ToString(), message.StopDetails?.Explanation);
        if (message.StopReason == "max_tokens")
            throw new InvalidOperationException("The response was cut off at max_tokens; try a smaller TitleBatchSize.");

        var text = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        return text.Length > 0 ? text : throw new JsonException("The response contained no text.");
    }

    // Models that accept the server-side refusal fallback (Haiku has none).
    private static bool SupportsServerFallback(string model) =>
        model is "claude-opus-5-5" or "claude-opus-5" or "claude-sonnet-5-5" or "claude-fable-5-2" or "claude-fable-5-1";

    private static Effort ParseEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "max" => Effort.Max,
        _ => Effort.Medium,
    };
}

/// <summary>Token use per model, and a list-price cost estimate.</summary>
public sealed class AiUsage
{
    private sealed class Counts
    {
        public long Calls, Input, Output, CacheRead, CacheWrite;
    }

    private readonly ConcurrentDictionary<string, Counts> _byModel = new();

    // USD per million tokens: input, output, cache read. Cache writes cost 1.25x input. (List prices; check anthropic.com/pricing.)
    private static readonly Dictionary<string, (double In, double Out, double CacheRead)> Prices = new()
    {
        ["claude-opus-5-5"] = (4.00, 20.00, 0.20),
        ["claude-sonnet-5-5"] = (2.00, 10.00, 0.10),
        ["claude-haiku-5-5"] = (0.10, 0.50, 0.01),
        ["claude-fable-5-2"] = (8.00, 40.00, 0.20),
    };

    public void Add(string model, BetaUsage usage)
    {
        var c = _byModel.GetOrAdd(model, _ => new Counts());
        lock (c)
        {
            c.Calls++;
            c.Input += usage.InputTokens;
            c.Output += usage.OutputTokens;
            c.CacheRead += usage.CacheReadInputTokens ?? 0;
            c.CacheWrite += usage.CacheCreationInputTokens ?? 0;
        }
    }

    public static double? Cost(string model, long input, long output, long cacheRead, long cacheWrite) =>
        Prices.TryGetValue(model, out var p)
            ? (input * p.In + output * p.Out + cacheRead * p.CacheRead + cacheWrite * p.In * 1.25) / 1_000_000
            : null;

    public double? TotalCost()
    {
        double total = 0;
        foreach (var (model, c) in _byModel)
        {
            if (Cost(model, c.Input, c.Output, c.CacheRead, c.CacheWrite) is not { } d) return null;
            total += d;
        }
        return total;
    }

    public string Describe()
    {
        if (_byModel.IsEmpty) return "no API calls made";
        return string.Join("\n", _byModel.Select(kv =>
        {
            var c = kv.Value;
            var cost = Cost(kv.Key, c.Input, c.Output, c.CacheRead, c.CacheWrite);
            return $"{kv.Key}: {c.Calls} calls, {c.Input:N0} input + {c.CacheRead:N0} cache-read + {c.CacheWrite:N0} cache-write tokens, " +
                   $"{c.Output:N0} output tokens{(cost is { } d ? d < 0.01 ? ", under $0.01 at list prices" : $", about ${d:0.00} at list prices" : "")}";
        }));
    }
}
