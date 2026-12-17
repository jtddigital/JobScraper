using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

[Collection("http statics")]
public class FeedAndVersionTests
{
    private static Dictionary<string, JsonObject> Presets()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "presets"))) dir = dir.Parent;
        return Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "JobScraper", "presets"), "*.json")
            .ToDictionary(Path.GetFileNameWithoutExtension, f => TemplateLoader.ParseSiteObject(File.ReadAllText(f)))!;
    }

    // Apotex's SuccessFactors job feed (/googlefeed.xml), trimmed.
    private const string Feed = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss xmlns:g="http://base.google.com/ns/1.0" version="2.0"><channel><title>Apotex</title>
        <item><title>Technician, Distribution (Plainfield, IN, US, 46168)</title><description><![CDATA[<p>About the role</p>]]></description>
          <link>https://careers.apotex.com/job/Plainfield-Technician%2C-Distribution-IN-46168/606431517/</link>
          <guid isPermaLink="false">606431517</guid><g:id>606431517</g:id><g:expiration_date>2027-01-16</g:expiration_date>
          <g:employer>Apotex Inc.</g:employer><g:location>Plainfield, IN, US, 46168</g:location></item>
        <item><title>Scientist (Analytical) (Toronto (North York), ON, CA)</title>
          <link>https://careers.apotex.com/job/Toronto-Scientist/606431999/</link><g:id>606431999</g:id>
          <g:location>Toronto (North York), ON, CA</g:location></item>
        </channel></rss>
        """;

    [Fact]
    public void SuccessFactors_reads_the_whole_job_feed_in_one_request()
    {
        var site = new JsonObject { ["name"] = "Apotex", ["company"] = "Apotex", ["preset"] = "successfactors", ["vars"] = new JsonObject { ["host"] = "careers.apotex.com" } };
        var t = TemplateLoader.Resolve(site, Presets(), "test");
        Assert.Equal("https://careers.apotex.com/googlefeed.xml", t.Request.Url);
        Assert.True(SiteScraper.IsSingleRequest(t));
        var items = PageParsers.For(t).Parse(Feed, new Uri(t.Request.Url), t).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal("606431517", items[0]["id"]); // the same id as the search pages' links, so no job is added twice
        Assert.Equal("Technician, Distribution", items[0]["title"]);
        Assert.Equal("Plainfield, IN, US, 46168", items[0]["location"]);
        Assert.Equal("https://careers.apotex.com/job/Plainfield-Technician%2C-Distribution-IN-46168/606431517/", items[0]["url"]);
        Assert.Equal("Scientist (Analytical)", items[1]["title"]); // a location with parentheses of its own
    }

    [Fact]
    public void Oracle_and_Radancy_ask_for_big_pages()
    {
        var p = Presets();
        Assert.Equal(200, TemplateLoader.Resolve(new JsonObject { ["name"] = "O", ["preset"] = "oracle", ["vars"] = new JsonObject { ["host"] = "h", ["site"] = "CX" } }, p, "t").Pagination!.PageSize);
        Assert.Equal(500, TemplateLoader.Resolve(new JsonObject { ["name"] = "R", ["preset"] = "radancy", ["vars"] = new JsonObject { ["host"] = "h" } }, p, "t").Pagination!.PageSize);
    }

    /// <summary>Answers with ETag "v1", and 304 to If-None-Match: "v1".</summary>
    private sealed class Versioned : HttpMessageHandler
    {
        public int Calls;
        public string? LastIfNoneMatch;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            LastIfNoneMatch = request.Headers.TryGetValues("If-None-Match", out var v) ? v.First() : null;
            if (LastIfNoneMatch == "\"v1\"") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"jobs\":[{\"id\":\"1\",\"title\":\"A\"},{\"id\":\"2\",\"title\":\"B\"}]}", Encoding.UTF8, "application/json") };
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(resp);
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    [Fact]
    public async Task A_listing_that_hasnt_changed_is_not_read_again()
    {
        var h = new Versioned();
        var scraper = new SiteScraper(new Factory(h), NullLogger<SiteScraper>.Instance);
        var site = TemplateLoader.Resolve(new JsonObject
        {
            ["name"] = "Acme", ["type"] = "json", ["request"] = new JsonObject { ["url"] = "https://boards-api.example.com/acme/jobs" }, ["items"] = "jobs",
            ["fields"] = new JsonObject { ["id"] = "id", ["title"] = "title" },
        }, new Dictionary<string, JsonObject>(), "test");

        var first = new SiteScraper.ListingVersion();
        var r1 = await scraper.ScrapeFullAsync(site, default, version: first);
        Assert.Equal(2, r1.Jobs.Count);
        Assert.False(r1.Unchanged);
        Assert.Equal("\"v1\"", first.ETag);

        var second = new SiteScraper.ListingVersion { IfNoneMatch = first.ETag };
        var r2 = await scraper.ScrapeFullAsync(site, default, version: second);
        Assert.True(r2.Unchanged);
        Assert.Equal("\"v1\"", h.LastIfNoneMatch);
        Assert.Equal(2, h.Calls);
    }
}
