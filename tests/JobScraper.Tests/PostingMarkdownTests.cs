using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using JobScraper.Matching;

namespace JobScraper.Tests;

/// <summary>Postings become Markdown mechanically: same words, structure kept, page furniture left out.</summary>
public class PostingMarkdownTests
{
    private const string Posting = """
        <p>We are hiring a <strong>Senior Validation Lead</strong> to join our <em>Quality</em> team in Boston.</p>
        <h2>Responsibilities</h2>
        <ul>
          <li>Lead <b>GxP</b> computer system validation</li>
          <li>Own the Veeva Vault roadmap
            <ul><li>Partner with QA</li></ul>
          </li>
        </ul>
        <h3>Requirements</h3>
        <ol><li>10+ years in pharma IT</li><li>Bachelor's degree</li></ol>
        <p>Pay: $150,000&nbsp;-&nbsp;$170,000.<br>Apply at <a href="https://example.com/apply">our careers page</a>.</p>
        """;

    private static string Convert(string html) => PostingFetcher.ToText(html);

    [Fact]
    public void StructureBecomesMarkdown()
    {
        Assert.Equal("""
            We are hiring a **Senior Validation Lead** to join our *Quality* team in Boston.

            ## Responsibilities

            - Lead **GxP** computer system validation
            - Own the Veeva Vault roadmap
              - Partner with QA

            ### Requirements

            1. 10+ years in pharma IT
            2. Bachelor's degree

            Pay: $150,000 - $170,000.
            Apply at [our careers page](https://example.com/apply).
            """.Replace("\r\n", "\n"), Convert(Posting));
    }

    /// <summary>The words of a text, without Markdown markers and link targets.</summary>
    private static List<string> Words(string s) =>
        [.. Regex.Replace(Regex.Replace(s, @"\]\([^)]*\)", ""), @"[*#\[\]`>|]|(?m)^\s*(-|\d+\.)\s", " ")
            .Split((char[])[' ', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries)];

    [Fact]
    public void EveryWordIsKeptInOrder()
    {
        // The page's text, node by node (so adjacent list items don't run together).
        var body = new HtmlParser().ParseDocument($"<body>{Posting}</body>").Body!;
        var page = string.Join(" ", body.Descendants<IText>().Select(t => t.Data));
        // Same characters in the same order, apart from whitespace and the Markdown markers.
        Assert.Equal(string.Concat(Words(page)), string.Concat(Words(Convert(Posting))));
    }

    [Fact]
    public void PageFurnitureIsLeftOut()
    {
        var html = """
            <body><header>Acme Careers <nav><a href="/">Home</a> Sign in</nav></header>
            <div class="cookie-banner">We use cookies <button>Accept</button></div>
            <main><h1>Validation Lead</h1><p>Lead validation for <strong>GxP</strong> systems.</p>
            <div class="share-buttons">Share on LinkedIn</div><div class="similar-jobs">Similar jobs: QA Analyst</div></main>
            <footer>© Acme 2026</footer><script>track()</script></body>
            """;
        var md = PostingFetcher.ToText(html);
        Assert.Equal("# Validation Lead\n\nLead validation for **GxP** systems.", md);
    }

    [Fact]
    public void PlainTextIsKeptAsItIs()
    {
        Assert.Equal("Line one\nLine two\n\nNext paragraph", PostingFetcher.ToText("Line one  \r\nLine two\r\n\r\n\r\nNext paragraph"));
    }
}
