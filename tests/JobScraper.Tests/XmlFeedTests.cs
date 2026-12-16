using System.Text.Json.Nodes;
using JobScraper.Companies;
using JobScraper.Scraping;
using JobScraper.Templates;

namespace JobScraper.Tests;

public class XmlFeedTests
{
    private const string Rss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0" xmlns:tt="https://teamtailor.com/locations">
          <channel>
            <title>Acme US</title>
            <item>
              <title>QA Specialist II</title>
              <description>&lt;p&gt;Long text&lt;/p&gt;</description>
              <pubDate>Mon, 07 Dec 2026 11:30:20 -0500</pubDate>
              <link>https://acme.na.teamtailor.com/jobs/754899-qa-specialist-ii</link>
              <guid>7b5fa52b</guid>
              <tt:locations><tt:location><tt:name/><tt:city>Hopkinton</tt:city><tt:country>United States</tt:country></tt:location></tt:locations>
              <tt:department>Quality Assurance</tt:department>
            </item>
            <item>
              <title>Project Engineer</title>
              <pubDate>Tue, 01 Dec 2026 09:00:00 +0000</pubDate>
              <link>https://acme.na.teamtailor.com/jobs/733736-project-engineer</link>
              <tt:locations>
                <tt:location><tt:city>Boston</tt:city></tt:location>
                <tt:location><tt:city>Hopkinton</tt:city></tt:location>
              </tt:locations>
            </item>
          </channel>
        </rss>
        """;

    private static JsonObject Preset(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "presets", name + ".json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return TemplateLoader.ParseSiteObject(File.ReadAllText(Path.Combine(dir.FullName, "src", "JobScraper", "presets", name + ".json")));
    }

    [Fact]
    public void TeamtailorFeedGivesEveryJob()
    {
        var site = new JsonObject { ["name"] = "Acme", ["company"] = "Acme", ["preset"] = "teamtailor", ["vars"] = new JsonObject { ["host"] = "acme.na.teamtailor.com" } };
        var t = TemplateLoader.Resolve(site, new Dictionary<string, JsonObject> { ["teamtailor"] = Preset("teamtailor") }, "test");
        Assert.Equal("https://acme.na.teamtailor.com/jobs.rss", t.Request.Url);

        var page = PageParsers.For(t).Parse(Rss, new Uri(t.Request.Url), t);
        Assert.Equal(2, page.Items.Count);
        var a = page.Items[0];
        Assert.Equal("754899", a["id"]);
        Assert.Equal("QA Specialist II", a["title"]);
        Assert.Equal("Hopkinton", a["location"]);
        Assert.Equal("Quality Assurance", a["department"]);
        Assert.Equal("https://acme.na.teamtailor.com/jobs/754899-qa-specialist-ii", a["url"]);
        Assert.Equal("2026-12-07", a["posted"]);
        Assert.Equal("Boston; Hopkinton", page.Items[1]["location"]);
        Assert.Equal("2026-12-01", page.Items[1]["posted"]);
    }

    [Fact]
    public void XmlBecomesJson()
    {
        var json = JsonNode.Parse(XmlJson.Convert("""<feed a="1"><job id="7">Text<b>x</b></job><job><b>y</b></job></feed>"""))!;
        Assert.Equal("1", (string?)json["feed"]!["@a"]);
        Assert.Equal(2, json["feed"]!["job"]!.AsArray().Count);
        Assert.Equal("7", (string?)json["feed"]!["job"]![0]!["@id"]);
        Assert.Equal("Text", (string?)json["feed"]!["job"]![0]!["#text"]);
    }

    [Theory]
    [InlineData("Mon, 07 Dec 2026 23:30:20 -0500", "2026-12-08")]
    [InlineData("Mon, 07 Dec 2026 11:30:20 GMT", "2026-12-07")]
    [InlineData("Mon, 07 Dec 2026 23:30:20 EST", "2026-12-08")]
    [InlineData("2026-12-07T10:00:00Z", "2026-12-07")]
    public void ReadsRssDates(string value, string expected) =>
        Assert.Equal(expected, FieldPostProcessor.ParseDate(value)!.Value.UtcDateTime.ToString("yyyy-MM-dd"));

    [Theory]
    [InlineData("https://roslinctus.na.teamtailor.com/jobs", "roslinctus.na.teamtailor.com")]
    [InlineData("https://acme.teamtailor.com/jobs/123-engineer", "acme.teamtailor.com")]
    public void RecognizesTeamtailorUrls(string url, string host)
    {
        var c = BoardFinder.ParseBoardUrl(url);
        Assert.NotNull(c);
        Assert.Equal("teamtailor", c.Preset);
        Assert.Equal(host, c.Vars["host"]);
    }

    [Fact]
    public void IgnoresTeamtailorsOwnSite() => Assert.Null(BoardFinder.ParseBoardUrl("https://www.teamtailor.com/en/"));

    [Fact]
    public void RecognizesTeamtailorOnTheCompanysDomain()
    {
        var c = Assert.Single(BoardFinder.FromPage(new Uri("https://careers.acme.com/jobs"),
            """<link rel="stylesheet" href="https://assets.teamtailor-cdn.com/assets/app.css"><a href="https://www.teamtailor.com">Powered by Teamtailor</a>"""));
        Assert.Equal("teamtailor", c.Preset);
        Assert.Equal("careers.acme.com", c.Vars["host"]);
    }
}
