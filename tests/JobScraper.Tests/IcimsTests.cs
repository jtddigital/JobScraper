using System.Text.Json.Nodes;
using JobScraper.Companies;
using JobScraper.Scraping;
using JobScraper.Templates;

namespace JobScraper.Tests;

public class IcimsTests
{
    private const string Portal = """
        <html><body><ul class="container-fluid iCIMS_JobsTable">
        <li class="iCIMS_JobCardItem"><div class="row">
          <div class="col-xs-6 header left"><span class="sr-only field-label">Location</span><span >
        US-NJ-Cranbury</span></div>
          <div class="col-xs-6 header right"><span class="sr-only field-label">ID</span><span >2026-2164</span></div>
          <div class="col-xs-12 title">
            <a href="https://careers-acme.icims.com/jobs/2164/research-associate-ii%2c-translational-r%26d/job?in_iframe=1" class="iCIMS_Anchor" title="2164 - Research Associate II">
              <span class="sr-only field-label">Title</span><h3 >
        Research Associate II, Translational R&amp;D</h3></a>
          </div>
        </div></li>
        <li class="iCIMS_JobCardItem"><div class="row">
          <div class="col-xs-6 header left"><span class="sr-only field-label">Location</span><span>US-Remote</span></div>
          <div class="col-xs-12 title"><a href="https://careers-acme.icims.com/jobs/2150/manager/job?in_iframe=1" class="iCIMS_Anchor"><h3>Manager</h3></a></div>
        </div></li>
        </ul></body></html>
        """;

    private const string Api = """
        {"jobs":[{"data":{"req_id":"5145","slug":"5145","title":"Associate Director, Analytical R&D","full_location":"High Point, North Carolina",
          "location_name":"Cambrex - High Point","category":[" Analytical Development"],"posted_date":"2026-11-16T17:33:00+0000",
          "meta_data":{"canonical_url":"https://careers.acme.com/jobs/5145?lang=en-us"}}},
          {"data":{"req_id":"13157","slug":"13157","title":"Experienced CRA","full_location":"United Kingdom","department":"Clinical Operations",
          "posted_date":"2026-12-15T14:26:00+0000"}}],
         "totalCount":2,"count":2}
        """;

    private static SiteTemplate Template(string preset, string host)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "presets"))) dir = dir.Parent;
        var presets = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "JobScraper", "presets"), "*.json")
            .ToDictionary(Path.GetFileNameWithoutExtension, f => TemplateLoader.ParseSiteObject(File.ReadAllText(f)))!;
        var site = new JsonObject { ["name"] = "Acme", ["company"] = "Acme", ["preset"] = preset, ["vars"] = new JsonObject { ["host"] = host } };
        return TemplateLoader.Resolve(site, presets!, "test");
    }

    [Fact]
    public void PortalListGivesEachJob()
    {
        var t = Template("icims", "careers-acme.icims.com");
        Assert.Equal("https://careers-acme.icims.com/jobs/search?ss=1&in_iframe=1&pr=${page}", t.Request.Url);
        var page = PageParsers.For(t).Parse(Portal, new Uri("https://careers-acme.icims.com/jobs/search?ss=1&in_iframe=1&pr=0"), t);
        Assert.Equal(2, page.Items.Count);
        var a = page.Items[0];
        Assert.Equal("2164", a["id"]);
        Assert.Equal("Research Associate II, Translational R&D", a["title"]);
        Assert.Equal("US-NJ-Cranbury", a["location"]);
        Assert.Equal("https://careers-acme.icims.com/jobs/2164/research-associate-ii%2c-translational-r%26d/job", a["url"]);
        Assert.Equal("https://careers-acme.icims.com/jobs/${id}/job?in_iframe=1", t.Detail!.Url);
        Assert.Equal("https://careers-acme.icims.com/jobs/${id}/job?in_iframe=1", t.Posting!.Url);
    }

    [Fact]
    public void CareerSiteApiGivesEachJob()
    {
        var t = Template("icims-site", "careers.acme.com");
        var page = PageParsers.For(t).Parse(Api, new Uri("https://careers.acme.com/api/jobs?page=1&limit=100"), t);
        Assert.Equal(2, page.Total);
        var a = page.Items[0];
        Assert.Equal("5145", a["id"]);
        Assert.Equal("High Point, North Carolina", a["location"]);
        Assert.Equal("Analytical Development", a["department"]?.Trim());
        Assert.Equal("https://careers.acme.com/jobs/5145", a["url"]);
        Assert.Equal("2026-11-16", a["posted"]);
        Assert.Equal("Clinical Operations", page.Items[1]["department"]);
    }

    [Fact]
    public void LocationFromTheCardsExtraFields()
    {
        const string card = """
            <ul><li class="iCIMS_JobCardItem"><div class="row">
              <div class="col-xs-6 header left"></div>
              <div class="col-xs-12 title"><a href="https://careers-acme.icims.com/jobs/2478/rep/job?in_iframe=1" class="iCIMS_Anchor"><h3>Sales Representative</h3></a></div>
              <div class="col-xs-12 additionalFields"><dl class="iCIMS_JobHeaderGroup">
                <div class="iCIMS_JobHeaderTag"><dt class="iCIMS_JobHeaderField">Job ID</dt><dd class="iCIMS_JobHeaderData"><span>2026-2478</span></dd></div>
                <div class="iCIMS_JobHeaderTag"><dt class="iCIMS_JobHeaderField"><span class="glyphicons glyphicons-map-marker"></span>
                  <span class="sr-only field-label">Job Location</span></dt><dd class="iCIMS_JobHeaderData"><span>
            US-KY-Lexington</span></dd></div>
              </dl></div></div></li></ul>
            """;
        var t = Template("icims", "careers-acme.icims.com");
        var page = PageParsers.For(t).Parse(card, new Uri("https://careers-acme.icims.com/jobs/search"), t);
        Assert.Equal("US-KY-Lexington", page.Items[0]["location"]);
    }

    [Theory]
    [InlineData("https://careers-rocketpharma.icims.com/jobs/2150/manager/job", "careers-rocketpharma.icims.com")]
    [InlineData("uscareers-fujifilm.icims.com/jobs/search?ss=1", "uscareers-fujifilm.icims.com")]
    public void RecognizesPortals(string url, string host)
    {
        var c = BoardFinder.ParseBoardUrl(url);
        Assert.NotNull(c);
        Assert.Equal("icims", c.Preset);
        Assert.Equal(host, c.Vars["host"]);
    }

    [Theory]
    [InlineData("https://careers.icims.com/careers-home/")]
    [InlineData("https://community.icims.com/s/article/x")]
    [InlineData("https://www.icims.com/")]
    public void IgnoresIcimsOwnSites(string url) => Assert.Null(BoardFinder.ParseBoardUrl(url));

    [Fact]
    public void FollowsAPortalsRedirectToTheCompanysSite()
    {
        var html = "\n\n<script type=\"text/javascript\">\nwindow.top.location.href = 'https:\\/\\/careers.pacira.com\\/jobs';\n</script>\n";
        Assert.Equal(new Uri("https://careers.pacira.com/jobs"), BoardFinder.ScriptRedirect(new Uri("https://careers-pacira.icims.com/jobs/search"), html));
        var c = Assert.Single(BoardFinder.FromPage(new Uri("https://careers.pacira.com/jobs"), """<div class="jibe-container header__row"></div>"""));
        Assert.Equal("icims-site", c.Preset);
        Assert.Equal("careers.pacira.com", c.Vars["host"]);
    }

    [Fact]
    public void ReadsIsoDatesWithoutAColonInTheOffset() =>
        Assert.Equal("2026-12-17", FieldPostProcessor.ParseDate("2026-12-16T23:38:00-0500")!.Value.UtcDateTime.ToString("yyyy-MM-dd"));
}
