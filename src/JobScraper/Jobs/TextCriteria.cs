using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace JobScraper.Jobs;

/// <summary>
/// The text filters used by the job table, the export and the automations (registered as SQL functions, see
/// <see cref="Data.JobDb.RegisterFunctions"/>, so they match the same way everywhere). A filter is a list of alternatives
/// separated by commas (or semicolons): "remote, boston" matches either, and every word of one alternative must appear
/// (case doesn't matter). A word or phrase in quotes must appear as a whole word: <c>"er"</c> matches "ER nurse" but not
/// "Manager", and <c>"vice president"</c> needs exactly that phrase.
/// </summary>
public static partial class TextCriteria
{
    /// <summary>One word to find: anywhere in the text, or (quoted) only as a whole word or phrase.</summary>
    private sealed record Term(string Text, Regex? Whole)
    {
        public bool In(string value) => Whole?.IsMatch(value) ?? value.Contains(Text, StringComparison.OrdinalIgnoreCase);
    }

    // Filters are parsed once and reused: a query calls these for every row.
    private static readonly ConcurrentDictionary<string, Term[][]> Parsed = new();
    private static readonly ConcurrentDictionary<string, Term[]> ParsedWords = new();

    /// <summary>The alternatives of a filter, split at commas and semicolons that aren't inside quotes.</summary>
    public static string[] Alternatives(string? filter)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in Straighten(filter ?? ""))
        {
            if (ch == '"') quoted = !quoted;
            if (!quoted && ch is ',' or ';')
            {
                list.Add(current.ToString());
                current.Clear();
            }
            else current.Append(ch);
        }
        list.Add(current.ToString());
        return [.. list.Select(a => a.Trim()).Where(a => a.Length > 0 && a != "\"\"")];
    }

    /// <summary>Phone keyboards type curly quotes.</summary>
    private static string Straighten(string s) => s.Replace('“', '"').Replace('”', '"').Replace('„', '"');

    /// <summary>The words of one alternative: quoted phrases (whole-word matches) and plain words.</summary>
    private static Term[] Terms(string alternative)
    {
        var terms = new List<Term>();
        foreach (Match m in Tokens().Matches(Straighten(alternative)))
        {
            if (m.Groups[1].Success)
            {
                var phrase = string.Join(' ', m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                if (phrase.Length == 0) continue;
                // Whole word: no letter or digit right before or after; spaces in the phrase match any run of spaces.
                var pattern = @"(?<![\p{L}\p{N}])" + string.Join(@"\s+", phrase.Split(' ').Select(Regex.Escape)) + @"(?![\p{L}\p{N}])";
                terms.Add(new Term(phrase, new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
            }
            else terms.Add(new Term(m.Groups[2].Value, null));
        }
        return [.. terms];
    }

    [GeneratedRegex("\"([^\"]*)\"?|([^\\s\"]+)")]
    private static partial Regex Tokens();

    private static Term[][] Compile(string filter)
    {
        if (Parsed.TryGetValue(filter, out var p)) return p;
        if (Parsed.Count > 256) Parsed.Clear();
        return Parsed[filter] = [.. Alternatives(filter).Select(Terms).Where(t => t.Length > 0)];
    }

    /// <summary>Whether <paramref name="value"/> matches one of the alternatives; an empty filter gives <paramref name="emptyMatches"/>.</summary>
    public static bool AnyOf(string? filter, string value, bool emptyMatches = true)
    {
        var alternatives = Compile(filter ?? "");
        if (alternatives.Length == 0) return emptyMatches;
        foreach (var terms in alternatives)
        {
            var all = true;
            foreach (var term in terms)
            {
                if (term.In(value)) continue;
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

    /// <summary>The search box: every word (or quoted phrase, as a whole word) of <paramref name="filter"/> must appear.</summary>
    public static bool AllWords(string? filter, string value)
    {
        var key = filter ?? "";
        if (!ParsedWords.TryGetValue(key, out var terms))
        {
            if (ParsedWords.Count > 256) ParsedWords.Clear();
            ParsedWords[key] = terms = Terms(key);
        }
        foreach (var term in terms)
            if (!term.In(value)) return false;
        return true;
    }
}
