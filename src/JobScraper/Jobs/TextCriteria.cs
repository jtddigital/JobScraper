using System.Collections.Concurrent;

namespace JobScraper.Jobs;

/// <summary>
/// The text filters used by the job table, the export and the automations (registered as SQL functions, see
/// <see cref="Data.JobDb.RegisterFunctions"/>, so they match the same way everywhere). A filter is a list of alternatives
/// separated by commas (or semicolons): "remote, boston" matches either, and every word of one alternative must appear
/// (case doesn't matter).
/// </summary>
public static class TextCriteria
{
    // Filters are parsed once and reused: a query calls these for every row.
    private static readonly ConcurrentDictionary<string, string[][]> Parsed = new();

    public static string[] Alternatives(string? filter) =>
        (filter ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[][] Compile(string filter)
    {
        if (Parsed.TryGetValue(filter, out var p)) return p;
        if (Parsed.Count > 256) Parsed.Clear();
        return Parsed[filter] = Alternatives(filter).Select(alt => alt.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    }

    /// <summary>Whether <paramref name="value"/> matches one of the alternatives; an empty filter gives <paramref name="emptyMatches"/>.</summary>
    public static bool AnyOf(string? filter, string value, bool emptyMatches = true)
    {
        var alternatives = Compile(filter ?? "");
        if (alternatives.Length == 0) return emptyMatches;
        foreach (var words in alternatives)
        {
            var all = true;
            foreach (var word in words)
            {
                if (value.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
                all = false;
                break;
            }
            if (all) return true;
        }
        return false;
    }

    /// <summary>"Has any of <paramref name="include"/> but none of <paramref name="exclude"/>"; empty parts don't restrict.</summary>
    public static bool Passes(string? include, string? exclude, string value) =>
        AnyOf(include, value, emptyMatches: true) && !AnyOf(exclude, value, emptyMatches: false);

    /// <summary>The search box: every word of <paramref name="filter"/> must appear in <paramref name="value"/>.</summary>
    public static bool AllWords(string? filter, string value)
    {
        foreach (var word in (filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!value.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
