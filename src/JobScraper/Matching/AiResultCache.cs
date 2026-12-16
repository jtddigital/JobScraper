using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobScraper.Matching;

public sealed record TitleRecord(string Title, string Profile, string Model, string Match, string Reason, DateTimeOffset At);

public sealed record AnalysisRecord(string Key, string Profile, string Model, PostingAnalysis Result, string PostingSource,
    string? PostingProblem, DateTimeOffset At);

/// <summary>
/// Every AI result, appended to JSONL files next to the CSV (output/ai/). Results are keyed by the profile hash (resume +
/// context), so nothing is paid for twice, a crash loses nothing, and results can be re-applied to the CSV at any time
/// (for example after closing it in Excel). Editing the resume or context file starts a fresh set of results.
/// </summary>
public sealed partial class AiResultCache
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _titlesPath;
    private readonly string _analysesPath;
    private readonly Dictionary<string, TitleRecord> _titles = new();
    private readonly Dictionary<string, AnalysisRecord> _analyses = new();
    private readonly Lock _lock = new();

    public AiResultCache(string directory)
    {
        Directory.CreateDirectory(directory);
        _titlesPath = Path.Combine(directory, "title-screen.jsonl");
        _analysesPath = Path.Combine(directory, "analysis.jsonl");
        foreach (var r in ReadLines<TitleRecord>(_titlesPath)) _titles[TitleKey(r.Profile, r.Title)] = r;
        foreach (var r in ReadLines<AnalysisRecord>(_analysesPath)) _analyses[$"{r.Profile}|{r.Key}"] = r;
    }

    public TitleRecord? GetTitle(string profile, string title)
    {
        lock (_lock) return _titles.GetValueOrDefault(TitleKey(profile, title));
    }

    public AnalysisRecord? GetAnalysis(string profile, string jobKey)
    {
        lock (_lock) return _analyses.GetValueOrDefault($"{profile}|{jobKey}");
    }

    public void Put(TitleRecord r)
    {
        lock (_lock)
        {
            _titles[TitleKey(r.Profile, r.Title)] = r;
            File.AppendAllText(_titlesPath, JsonSerializer.Serialize(r, Json) + "\n");
        }
    }

    public void Put(AnalysisRecord r)
    {
        lock (_lock)
        {
            _analyses[$"{r.Profile}|{r.Key}"] = r;
            File.AppendAllText(_analysesPath, JsonSerializer.Serialize(r, Json) + "\n");
        }
    }

    /// <summary>Titles are matched case- and whitespace-insensitively, so identical titles across companies are screened once.</summary>
    public static string NormalizeTitle(string title) => Spaces().Replace(title.Trim().ToLowerInvariant(), " ");

    private static string TitleKey(string profile, string title) => $"{profile}|{NormalizeTitle(title)}";

    private static IEnumerable<T> ReadLines<T>(string path)
    {
        if (!File.Exists(path)) yield break;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            T? item;
            try { item = JsonSerializer.Deserialize<T>(line, Json); }
            catch (JsonException) { continue; } // a line cut short by a crash
            if (item is not null) yield return item;
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
