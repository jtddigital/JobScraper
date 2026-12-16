using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace JobScraper.Matching;

/// <summary>
/// Turns a posting's HTML into Markdown, mechanically: headings, paragraphs, lists, bold, italics, links, quotes, code and
/// tables become their Markdown forms, and every word stays exactly as it was (nothing is reworded, shortened or added).
/// Page furniture that isn't the posting (scripts, navigation, headers and footers, forms and buttons, cookie banners,
/// share and "similar jobs" boxes, images) is left out.
/// </summary>
public static partial class PostingMarkdown
{
    /// <summary>Elements that are never part of a posting's text.</summary>
    public const string Furniture =
        "script, style, noscript, svg, template, iframe, img, picture, video, audio, canvas, object, embed, input, select, textarea, " +
        "button, form, nav, header, footer, aside, dialog, [role=navigation], [role=banner], [role=contentinfo], [role=dialog], " +
        "[aria-hidden=true], [hidden], [class*=cookie], [id*=cookie], [class*=consent], [id*=consent], [class*=breadcrumb], " +
        "[class*=share], [class*=social], [class*=similar-job], [class*=related-job], [class*=similarJob], [class*=relatedJob]";

    /// <summary>The Markdown of an element's content (furniture removed first).</summary>
    public static string FromElement(IElement root)
    {
        foreach (var junk in root.QuerySelectorAll(Furniture).ToList()) junk.Remove();
        var sb = new StringBuilder();
        Blocks(root, sb, listDepth: 0);
        return Tidy(sb.ToString());
    }

    private static readonly HashSet<string> BlockTags =
    [
        "P", "DIV", "SECTION", "ARTICLE", "MAIN", "BODY", "HEADER", "FOOTER", "DL", "DD", "DT", "FIGURE", "FIGCAPTION", "CENTER", "ADDRESS",
    ];

    /// <summary>Block-level content: each block is separated by a blank line.</summary>
    private static void Blocks(INode node, StringBuilder sb, int listDepth)
    {
        var inline = new StringBuilder();
        void Flush()
        {
            var text = inline.ToString().Trim();
            if (text.Length > 0) sb.Append("\n\n").Append(text).Append("\n\n");
            inline.Clear();
        }

        foreach (var child in node.ChildNodes)
        {
            if (child is not IElement el)
            {
                if (child is IText t) inline.Append(Collapse(t.Data));
                continue;
            }
            switch (el.TagName)
            {
                case "H1" or "H2" or "H3" or "H4" or "H5" or "H6":
                    Flush();
                    var heading = Inline(el).Trim();
                    if (heading.Length > 0) sb.Append("\n\n").Append('#', el.TagName[1] - '0').Append(' ').Append(heading).Append("\n\n");
                    break;
                case "UL" or "OL":
                    Flush();
                    List(el, sb, listDepth);
                    break;
                case "BLOCKQUOTE":
                    Flush();
                    var quote = new StringBuilder();
                    Blocks(el, quote, listDepth);
                    var q = Tidy(quote.ToString());
                    if (q.Length > 0) sb.Append("\n\n").Append(string.Join('\n', q.Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l))).Append("\n\n");
                    break;
                case "PRE":
                    Flush();
                    sb.Append("\n\n```\n").Append(el.TextContent.TrimEnd()).Append("\n```\n\n");
                    break;
                case "HR":
                    Flush();
                    sb.Append("\n\n---\n\n");
                    break;
                case "TABLE":
                    Flush();
                    Table(el, sb);
                    break;
                case "BR":
                    inline.Append('\n');
                    break;
                default:
                    if (BlockTags.Contains(el.TagName) || HasBlockChild(el))
                    {
                        Flush();
                        Blocks(el, sb, listDepth);
                    }
                    else inline.Append(InlineElement(el));
                    break;
            }
        }
        Flush();
    }

    private static bool HasBlockChild(IElement el) =>
        el.Children.Any(c => BlockTags.Contains(c.TagName) || c.TagName is "UL" or "OL" or "TABLE" or "PRE" or "BLOCKQUOTE" or "HR"
                             || c.TagName.Length == 2 && c.TagName[0] == 'H' && char.IsDigit(c.TagName[1]));

    private static void List(IElement list, StringBuilder sb, int depth)
    {
        var ordered = list.TagName == "OL";
        var n = ordered && int.TryParse(list.GetAttribute("start"), out var start) ? start : 1;
        var indent = new string(' ', depth * 2);
        if (depth == 0) sb.Append("\n\n"); // a nested list follows its item's line directly
        foreach (var item in list.Children.Where(c => c.TagName == "LI"))
        {
            // The item's own text (nested lists follow it, indented).
            var own = new StringBuilder();
            foreach (var child in item.ChildNodes)
            {
                if (child is IElement e && e.TagName is "UL" or "OL") continue;
                own.Append(child is IElement ce ? (BlockTags.Contains(ce.TagName) ? " " + Inline(ce) + " " : InlineElement(ce)) : child is IText t ? Collapse(t.Data) : "");
            }
            var text = WhitespaceRun().Replace(own.ToString(), " ").Trim();
            var marker = ordered ? $"{n++}. " : "- ";
            if (text.Length > 0) sb.Append(indent).Append(marker).Append(text).Append('\n');
            foreach (var nested in item.Children.Where(c => c.TagName is "UL" or "OL")) List(nested, sb, depth + 1);
        }
        if (depth == 0) sb.Append('\n');
    }

    private static void Table(IElement table, StringBuilder sb)
    {
        var rows = table.QuerySelectorAll("tr").Select(r => r.Children.Where(c => c.TagName is "TD" or "TH").Select(c => Inline(c).Trim().Replace("|", "\\|")).ToList())
            .Where(r => r.Count > 0 && r.Any(c => c.Length > 0)).ToList();
        if (rows.Count == 0) return;
        var width = rows.Max(r => r.Count);
        sb.Append("\n\n");
        for (var i = 0; i < rows.Count; i++)
        {
            sb.Append("| ").Append(string.Join(" | ", rows[i].Concat(Enumerable.Repeat("", width - rows[i].Count)))).Append(" |\n");
            if (i == 0) sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", width))).Append('\n');
        }
        sb.Append('\n');
    }

    /// <summary>The inline content of a node (its children): text with bold, italics, code and links marked.</summary>
    private static string Inline(INode node)
    {
        var sb = new StringBuilder();
        foreach (var child in node.ChildNodes)
        {
            if (child is IText t) sb.Append(Collapse(t.Data));
            else if (child is IElement el) sb.Append(InlineElement(el));
        }
        return sb.ToString();
    }

    /// <summary>One inline element, with its own formatting (bold, italics, code, link) and its content.</summary>
    private static string InlineElement(IElement el)
    {
        if (el.TagName == "BR") return "\n";
        var inner = Inline(el);
        return el.TagName switch
        {
            "STRONG" or "B" => Wrap(inner, "**"),
            "EM" or "I" => Wrap(inner, "*"),
            "CODE" or "KBD" => Wrap(inner, "`"),
            "A" => Link(el, inner),
            _ => inner,
        };
    }

    /// <summary>Marks text, keeping its surrounding spaces outside the markers (Markdown needs that).</summary>
    private static string Wrap(string inner, string marker)
    {
        var trimmed = inner.Trim();
        if (trimmed.Length == 0) return inner;
        var lead = inner[..(inner.Length - inner.TrimStart().Length)];
        var trail = inner[inner.TrimEnd().Length..];
        return $"{lead}{marker}{trimmed}{marker}{trail}";
    }

    private static string Link(IElement a, string inner)
    {
        var href = a.GetAttribute("href") ?? "";
        var text = inner.Trim();
        if (text.Length == 0 || !Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto")) return inner;
        return inner.Replace(text, $"[{text}]({href.Replace(")", "%29").Replace(" ", "%20")})");
    }

    // HTML collapses runs of whitespace (including line breaks in the source) to one space.
    private static string Collapse(string s) => WhitespaceRun().Replace(s.Replace(' ', ' '), " ");

    /// <summary>Plain text (no HTML) as given: only line endings and trailing spaces are tidied.</summary>
    public static string FromText(string text) => Tidy(text.Replace("\r\n", "\n").Replace(' ', ' '));

    private static string Tidy(string s)
    {
        var lines = s.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).ToList();
        // Leading spaces matter only for nested list items; elsewhere they're leftovers of the source's indentation.
        lines = [.. lines.Select(l => NestedItem().IsMatch(l) ? l : l.TrimStart())];
        var joined = string.Join('\n', lines);
        joined = ManyBlankLines().Replace(joined, "\n\n");
        return joined.Trim();
    }

    [GeneratedRegex(@"[ \t\r\n\f\v]+")]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyBlankLines();

    [GeneratedRegex(@"^ +(- |\d+\. )")]
    private static partial Regex NestedItem();
}
