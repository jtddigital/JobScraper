using System.Text.Json;

namespace JobScraper.Scraping;

/// <summary>
/// Tiny path language for templates: <c>a.b.c</c>, <c>a[0].b</c>, <c>a[*].b</c> (fan out), <c>$</c> (the element itself).
/// Property names are matched case-sensitively first, then case-insensitively.
/// </summary>
public static class JsonPath
{
    public static IEnumerable<JsonElement> Select(JsonElement root, string? path)
    {
        IEnumerable<JsonElement> current = [root];
        if (string.IsNullOrWhiteSpace(path) || path == "$") return current;
        if (path.StartsWith("$.")) path = path[2..];
        else if (path.StartsWith('$')) path = path[1..];

        foreach (var token in Tokenize(path))
            current = current.SelectMany(e => Step(e, token));
        return current;
    }

    public static JsonElement? First(JsonElement root, string? path)
    {
        foreach (var e in Select(root, path)) return e;
        return null;
    }

    private static IEnumerable<JsonElement> Step(JsonElement e, string token)
    {
        if (token == "[*]")
        {
            if (e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray()) yield return item;
            yield break;
        }
        if (token.StartsWith('['))
        {
            if (e.ValueKind == JsonValueKind.Array && int.TryParse(token[1..^1], out var i))
            {
                var len = e.GetArrayLength();
                if (i < 0) i += len;
                if (i >= 0 && i < len) yield return e[i];
            }
            yield break;
        }
        if (e.ValueKind != JsonValueKind.Object) yield break;
        if (e.TryGetProperty(token, out var child)) { yield return child; yield break; }
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase)) { yield return p.Value; yield break; }
    }

    /// <summary>Splits <c>a.b[0][*].c</c> into <c>a</c>, <c>b</c>, <c>[0]</c>, <c>[*]</c>, <c>c</c>.</summary>
    private static IEnumerable<string> Tokenize(string path)
    {
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var rest = part;
            var bracket = rest.IndexOf('[');
            if (bracket != 0)
            {
                var name = bracket < 0 ? rest : rest[..bracket];
                yield return name;
                if (bracket < 0) continue;
                rest = rest[bracket..];
            }
            while (rest.StartsWith('['))
            {
                var end = rest.IndexOf(']');
                if (end < 0) throw new FormatException($"Unclosed '[' in path '{path}'.");
                yield return rest[..(end + 1)];
                rest = rest[(end + 1)..];
            }
        }
    }

    /// <summary>Renders an element as a plain string: strings unquoted, arrays of scalars joined with "; ".</summary>
    public static string? ToText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
        JsonValueKind.Array => string.Join("; ", e.EnumerateArray().Select(ToText).Where(s => !string.IsNullOrEmpty(s))),
        _ => e.GetRawText(),
    };
}
