namespace JobScraper.Jobs;

/// <summary>
/// The text filters used by the job table and by notifications. A filter is a list of alternatives separated by commas
/// (or semicolons): "remote, boston" matches either, and every word of one alternative must appear (case doesn't matter).
/// </summary>
public static class TextCriteria
{
    public static string[] Alternatives(string? filter) =>
        (filter ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Whether <paramref name="value"/> matches one of the alternatives; an empty filter gives <paramref name="emptyMatches"/>.</summary>
    public static bool AnyOf(string? filter, string value, bool emptyMatches = true)
    {
        var alternatives = Alternatives(filter);
        if (alternatives.Length == 0) return emptyMatches;
        return alternatives.Any(alt => alt.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => value.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>"Has any of <paramref name="include"/> but none of <paramref name="exclude"/>"; empty parts don't restrict.</summary>
    public static bool Passes(string? include, string? exclude, string value) =>
        AnyOf(include, value, emptyMatches: true) && !AnyOf(exclude, value, emptyMatches: false);
}
