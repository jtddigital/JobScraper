using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using JobScraper.Templates;

namespace JobScraper.Scraping;

/// <summary>Result of parsing one fetched page: the raw field values per job, plus paging hints.</summary>
public sealed record ParsedPage(IReadOnlyList<Dictionary<string, string?>> Items, int? Total, string? NextUrl);

public interface IPageParser
{
    ParsedPage Parse(string content, Uri pageUri, SiteTemplate template);
}

public static class PageParsers
{
    public static IPageParser For(SiteTemplate t) => t.Type switch
    {
        "json" => new JsonPageParser(),
        "html" => new HtmlPageParser(),
        "xml" => new XmlPageParser(),
        "js" => new JsPageParser(),
        _ => throw new NotSupportedException($"Template type '{t.Type}' is not supported."),
    };

    /// <summary>Applies <c>contentRegex</c> (pull the payload out of a larger page, e.g. JSON assigned to a script variable).</summary>
    public static string Unwrap(string content, SiteTemplate t)
    {
        if (t.ContentRegex is null) return content;
        var m = Regex.Match(content, t.ContentRegex, RegexOptions.Singleline, TimeSpan.FromSeconds(5));
        if (!m.Success) throw new InvalidDataException($"contentRegex did not match the response from {t.Request.Url}.");
        return m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
    }
}

/// <summary>Reads one field from a JSON item or an HTML element. Shared by listing parsers and detail lookups.</summary>
public static class FieldReader
{
    /// <summary>
    /// JSON: <c>a.b</c> paths; <c>a|b</c> takes the first path with a value; <c>a + b</c> joins several values with ", ".
    /// </summary>
    public static string? FromJson(JsonElement item, FieldSpec spec, Uri pageUri)
    {
        string? raw = null;
        if (spec.Const is null)
        {
            var parts = new List<string>();
            foreach (var part in (spec.Path ?? "").Split(" + "))
            {
                foreach (var path in part.Split('|'))
                {
                    var matches = JsonPath.Select(item, path.Trim()).Select(JsonPath.ToText).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                    if (matches.Count > 0) { parts.Add(string.Join("; ", matches)); break; }
                }
            }
            raw = parts.Count == 0 ? null : string.Join(", ", parts.Distinct());
        }
        return FieldPostProcessor.Apply(spec, raw, pageUri);
    }

    /// <summary>HTML: a CSS selector relative to the element ("" = the element itself); <c>attr</c> reads an attribute.</summary>
    public static string? FromHtml(IElement element, FieldSpec spec, Uri pageUri)
    {
        string? raw = null;
        if (spec.Const is null)
        {
            var target = string.IsNullOrWhiteSpace(spec.Path) || spec.Path == "." ? element : element.QuerySelector(spec.Path);
            raw = target is null ? null : spec.Attr is null ? target.TextContent : target.GetAttribute(spec.Attr);

            // Links are almost always relative on career pages; make url fields absolute automatically.
            if (raw is not null && spec.Attr is "href" or "src" && spec.Transform is null)
                raw = FieldPostProcessor.Absolute(raw.Trim(), pageUri);
        }
        return FieldPostProcessor.Apply(spec, raw, pageUri);
    }
}

/// <summary>For JSON APIs. <c>items</c> and field paths use <see cref="JsonPath"/>.</summary>
public sealed class JsonPageParser : IPageParser
{
    public ParsedPage Parse(string content, Uri pageUri, SiteTemplate t) => ParseJson(PageParsers.Unwrap(content, t), pageUri, t);

    public static ParsedPage ParseJson(string json, Uri pageUri, SiteTemplate t)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var items = new List<Dictionary<string, string?>>();
        foreach (var item in ItemsOf(root, t.Items))
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, spec) in t.Fields)
                row[name] = FieldReader.FromJson(item, spec, pageUri);
            items.Add(row);
        }

        int? total = null;
        if (t.Pagination?.Total is { } totalPath && JsonPath.First(root, totalPath) is { ValueKind: JsonValueKind.Number } te)
            total = te.GetInt32();

        return new ParsedPage(items, total, null);
    }

    private static IEnumerable<JsonElement> ItemsOf(JsonElement root, string path)
    {
        foreach (var e in JsonPath.Select(root, path))
        {
            if (e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray()) yield return item;
            else if (e.ValueKind == JsonValueKind.Object)
                yield return e;
        }
    }
}

/// <summary>
/// For XML feeds (RSS, Atom, XML job feeds). The XML is read as JSON (see <see cref="XmlJson"/>), so <c>items</c> and
/// field paths are the same <see cref="JsonPath"/> paths as for JSON: <c>rss.channel.item</c>, <c>link</c>, an attribute
/// as <c>@name</c>. Namespace prefixes are dropped (<c>tt:city</c> is <c>city</c>).
/// </summary>
public sealed class XmlPageParser : IPageParser
{
    public ParsedPage Parse(string content, Uri pageUri, SiteTemplate t) =>
        JsonPageParser.ParseJson(XmlJson.Convert(PageParsers.Unwrap(content, t)), pageUri, t);
}

/// <summary>
/// For job data written as a JavaScript value in a page's script (pick it out with <c>contentRegex</c>), such as
/// <c>listing.values['x'] = [{ title: "...", ... }];</c>: like JSON, but keys may be unquoted, strings single-quoted, and
/// lists may end with a comma. Paths are the same as for JSON.
/// </summary>
public sealed class JsPageParser : IPageParser
{
    public ParsedPage Parse(string content, Uri pageUri, SiteTemplate t) =>
        JsonPageParser.ParseJson(JsLiteral.ToJson(PageParsers.Unwrap(content, t)), pageUri, t);
}

/// <summary>Turns a JavaScript object or array literal into JSON (quotes keys, converts single-quoted strings, drops trailing commas).</summary>
public static class JsLiteral
{
    public static string ToJson(string js)
    {
        var sb = new System.Text.StringBuilder(js.Length + 64);
        var i = 0;
        while (i < js.Length)
        {
            var c = js[i];
            if (c is '"' or '\'')
            {
                // A string: copied as a double-quoted JSON string.
                var quote = c;
                sb.Append('"');
                for (i++; i < js.Length && js[i] != quote; i++)
                {
                    if (js[i] == '\\' && i + 1 < js.Length)
                    {
                        var next = js[i + 1];
                        if (next == '\'') sb.Append('\'');                  // \' is just ' in JSON
                        else if (next is 'x' && i + 3 < js.Length) { sb.Append("\\u00").Append(js, i + 2, 2); i += 2; }
                        else sb.Append('\\').Append(next);
                        i++;
                    }
                    else if (js[i] == '"') sb.Append("\\\"");
                    else if (js[i] < ' ') sb.Append("\\u").Append(((int)js[i]).ToString("x4"));
                    else sb.Append(js[i]);
                }
                sb.Append('"');
                i++;
            }
            else if (c == '/' && i + 1 < js.Length && js[i + 1] == '/')
            {
                while (i < js.Length && js[i] != '\n') i++;              // a line comment
            }
            else if (c == '/' && i + 1 < js.Length && js[i + 1] == '*')
            {
                var end = js.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? js.Length : end + 2;                         // a block comment
            }
            else if (char.IsLetter(c) || c is '_' or '$')
            {
                // A word: a key (quoted) when a colon follows, otherwise true/false/null (undefined becomes null).
                var start = i;
                while (i < js.Length && (char.IsLetterOrDigit(js[i]) || js[i] is '_' or '$')) i++;
                var word = js[start..i];
                var k = i;
                while (k < js.Length && char.IsWhiteSpace(js[k])) k++;
                if (k < js.Length && js[k] == ':') sb.Append('"').Append(word).Append('"');
                else sb.Append(word == "undefined" ? "null" : word);
            }
            else if (c == ',')
            {
                // A trailing comma before } or ] (spaces and comments between) is dropped.
                var k = SkipSpace(js, i + 1);
                if (k >= js.Length || js[k] is not ('}' or ']')) sb.Append(',');
                i++;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    private static int SkipSpace(string js, int k)
    {
        while (k < js.Length)
        {
            if (char.IsWhiteSpace(js[k])) k++;
            else if (js[k] == '/' && k + 1 < js.Length && js[k + 1] == '/') { while (k < js.Length && js[k] != '\n') k++; }
            else if (js[k] == '/' && k + 1 < js.Length && js[k + 1] == '*') { var end = js.IndexOf("*/", k + 2, StringComparison.Ordinal); k = end < 0 ? js.Length : end + 2; }
            else break;
        }
        return k;
    }
}

/// <summary>
/// XML as JSON: <c>{ "root": { ... } }</c>. An element with only text is a string; otherwise an object of its attributes
/// (<c>@name</c>), its child elements by local name (an array when a name repeats) and any text of its own (<c>#text</c>).
/// </summary>
public static class XmlJson
{
    public static string Convert(string xml)
    {
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null };
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF', ' ', '\r', '\n', '\t')), settings);
        var root = System.Xml.Linq.XElement.Load(reader);
        return new System.Text.Json.Nodes.JsonObject { [root.Name.LocalName] = Node(root) }.ToJsonString();
    }

    private static System.Text.Json.Nodes.JsonNode Node(System.Xml.Linq.XElement e)
    {
        var attrs = e.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
        if (!e.HasElements && attrs.Count == 0) return System.Text.Json.Nodes.JsonValue.Create(e.Value)!;
        var o = new System.Text.Json.Nodes.JsonObject();
        foreach (var a in attrs) o["@" + a.Name.LocalName] = a.Value;
        foreach (var g in e.Elements().GroupBy(c => c.Name.LocalName))
        {
            var nodes = g.Select(Node).ToList();
            o[g.Key] = nodes.Count == 1 ? nodes[0] : new System.Text.Json.Nodes.JsonArray([.. nodes]);
        }
        var text = string.Concat(e.Nodes().OfType<System.Xml.Linq.XText>().Select(t => t.Value)).Trim();
        if (text.Length > 0) o["#text"] = text;
        return o;
    }
}

/// <summary>For server-rendered HTML. <c>items</c> and field paths are CSS selectors.</summary>
public sealed class HtmlPageParser : IPageParser
{
    private static readonly HtmlParser Parser = new();

    public ParsedPage Parse(string content, Uri pageUri, SiteTemplate t)
    {
        content = PageParsers.Unwrap(content, t);
        if (t.ContentPath is not null)
        {
            using var json = JsonDocument.Parse(content);
            content = JsonPath.First(json.RootElement, t.ContentPath) is { ValueKind: JsonValueKind.String } html
                ? html.GetString()!
                : throw new InvalidDataException($"contentPath '{t.ContentPath}' did not point to an HTML string.");
        }

        using var doc = Parser.ParseDocument(content);

        var items = new List<Dictionary<string, string?>>();
        foreach (var el in doc.QuerySelectorAll(t.Items))
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, spec) in t.Fields)
                row[name] = FieldReader.FromHtml(el, spec, pageUri);
            items.Add(row);
        }

        string? next = null;
        if (t.Pagination?.NextSelector is { } sel && doc.QuerySelector(sel)?.GetAttribute("href") is { Length: > 0 } href)
            next = FieldPostProcessor.Absolute(href, pageUri);

        return new ParsedPage(items, null, next);
    }
}

/// <summary>Reads fields from a single job's detail response (see <see cref="DetailSpec"/>).</summary>
public static class DetailParser
{
    private static readonly HtmlParser Parser = new();

    public static Dictionary<string, string?> Parse(string content, Uri uri, DetailSpec d)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        switch (d.Type)
        {
            case "json":
            {
                using var doc = JsonDocument.Parse(content);
                foreach (var (name, spec) in d.Fields) values[name] = FieldReader.FromJson(doc.RootElement, spec, uri);
                break;
            }
            case "html":
            {
                using var doc = Parser.ParseDocument(content);
                foreach (var (name, spec) in d.Fields) values[name] = FieldReader.FromHtml(doc.DocumentElement, spec, uri);
                break;
            }
            case "jsonld":
            {
                using var doc = Parser.ParseDocument(content);
                foreach (var script in doc.QuerySelectorAll("script[type='application/ld+json']"))
                {
                    JsonDocument json;
                    try { json = JsonDocument.Parse(script.TextContent, new JsonDocumentOptions { AllowTrailingCommas = true }); }
                    catch (JsonException) { continue; }
                    using (json)
                    {
                        if (FindJobPosting(json.RootElement) is not { } posting) continue;
                        foreach (var (name, spec) in d.Fields) values[name] = FieldReader.FromJson(posting, spec, uri);
                        return values;
                    }
                }
                break;
            }
            default:
                throw new NotSupportedException($"Detail type '{d.Type}' is not supported.");
        }
        return values;
    }

    /// <summary>Finds the schema.org JobPosting object: the root, an element of a root array, or inside "@graph".</summary>
    private static JsonElement? FindJobPosting(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    if (FindJobPosting(item) is { } hit) return hit;
                return null;
            case JsonValueKind.Object:
                if (e.TryGetProperty("@type", out var type) && JsonPath.ToText(type)?.Contains("JobPosting") == true) return e;
                return e.TryGetProperty("@graph", out var graph) ? FindJobPosting(graph) : null;
            default:
                return null;
        }
    }
}
