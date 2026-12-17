using System.Text.Json;
using System.Text.Json.Nodes;
using JobScraper.Scraping;
using JobScraper.Templates;

namespace JobScraper.Tests;

public class JsLiteralTests
{
    [Fact]
    public void TurnsJavaScriptValuesIntoJson()
    {
        var json = JsLiteral.ToJson("""
            [ { title: "A \"quoted\" title", 'single': 'it\'s', url: "https:\/\/x.com\/a", n: 12, ok: true, none: undefined, // note
                list: [1, 2, ], tab: "a	b" , }, /* block */ ]
            """);
        var a = JsonNode.Parse(json)!.AsArray()[0]!;
        Assert.Equal("A \"quoted\" title", (string?)a["title"]);
        Assert.Equal("it's", (string?)a["single"]);
        Assert.Equal("https://x.com/a", (string?)a["url"]);
        Assert.Equal(12, (int)a["n"]!);
        Assert.True((bool)a["ok"]!);
        Assert.Null(a["none"]);
        Assert.Equal(2, a["list"]!.AsArray().Count);
        Assert.Equal("a\tb", (string?)a["tab"]);
    }

    // The careers page of Isto Biologics (HubSpot): jobs are written into a List.js script, as on the page in March 2026.
    private const string IstoPage = """
        <html><body><div class="listing"></div><script>
            listing.options['listing_content_bucket-module-7'] = { valueNames: ['intro_label', 'title'], page: 12, };
            listing.values['listing_content_bucket-module-7'] = [
                {
                  intro_label: "Warehouse",
                  title: "Warehouse Associate",
                  date: "null",
                  desc: "<p><span>Hopkinton, MA<\/span><\/p>",
                  category: "warehouse full-time",
                  listing__item: "\n  <div class=\"content-card  content-card--with-link\">\n    <a href=\"https:\/\/www.istobiologics.com\/warehouse-associate-hopkinton\"aria-label=\"clicking\"rel=\"noopener\"  target=\"_blank\" class=\"content-card__link warehouse full-time\"><span class=\"screen-reader-text\">Warehouse Associate<\/span><\/a>\n  <\/div>",
                },
                {
                  intro_label: "Quality",
                  title: "Quality Specialist II",
                  date: "null",
                  desc: "<p><span>Carlsbad, CA<\/span><\/p>",
                  category: "quality full-time",
                  listing__item: "<a href=\"https:\/\/www.istobiologics.com\/quality-specialist-ii-carlsbad-ca\" class=\"content-card__link\"><\/a>",
                },
              ];
            </script></body></html>
        """;

    [Fact]
    public void IstoBiologicsSiteReadsTheListingScript()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "sites"))) dir = dir.Parent;
        var file = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "JobScraper", "sites"), "isto-biologics.json", SearchOption.AllDirectories).Single();
        var t = TemplateLoader.Resolve(TemplateLoader.ReadSiteObjects(file)[0], new Dictionary<string, JsonObject>(), file);
        var page = PageParsers.For(t).Parse(IstoPage, new Uri(t.Request.Url), t);
        Assert.Equal(2, page.Items.Count);
        var a = page.Items[0];
        Assert.Equal("warehouse-associate-hopkinton", a["id"]);
        Assert.Equal("Warehouse Associate", a["title"]);
        Assert.Equal("Hopkinton, MA", a["location"]);
        Assert.Equal("Warehouse", a["department"]);
        Assert.Equal("https://www.istobiologics.com/warehouse-associate-hopkinton", a["url"]);
        Assert.Equal("Carlsbad, CA", page.Items[1]["location"]);

        // With no openings the list is empty, which is fine (no jobs, no error).
        Assert.Empty(PageParsers.For(t).Parse("<script>listing.values['x'] = [ ];  </script>", new Uri(t.Request.Url), t).Items);
    }
}
