using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JobScraper.Jobs;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

/// <summary>Fewer requests: short last pages, quick checks that stop at known jobs, and a cap on detail lookups.</summary>
[Collection("http statics")]
public class RequestEconomyTests
{
    /// <summary>A newest-first listing of <paramref name="total"/> jobs, 20 a page (page=1..), and a detail endpoint.</summary>
    private sealed class Listing(int total, bool giveTotal) : HttpMessageHandler
    {
        public int Pages, Details;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (request.RequestUri.AbsolutePath.StartsWith("/detail"))
            {
                Interlocked.Increment(ref Details);
                return Json("{\"posted\":\"2026-12-01\"}");
            }
            Interlocked.Increment(ref Pages);
            var page = int.Parse(q["page"] ?? "1");
            var size = int.Parse(q["size"] ?? "20");
            var jobs = Enumerable.Range((page - 1) * size, size).Where(i => i < total)
                .Select(i => new JsonObject { ["id"] = $"j{i}", ["title"] = $"Job {i}" });
            var body = new JsonObject { ["jobs"] = new JsonArray([.. jobs]) };
            if (giveTotal) body["total"] = total;
            return Json(body.ToJsonString());
        }

        private static Task<HttpResponseMessage> Json(string s) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") });
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static SiteTemplate Site(JsonObject pagination, string url = "https://jobs.example.com/list?page=${page}&size=${pageSize}", JsonObject? detail = null)
    {
        var site = new JsonObject
        {
            ["name"] = "Acme", ["type"] = "json", ["request"] = new JsonObject { ["url"] = url }, ["items"] = "jobs",
            ["fields"] = new JsonObject { ["id"] = "id", ["title"] = "title" }, ["pagination"] = pagination.DeepClone(),
        };
        if (detail is not null) site["detail"] = detail;
        return TemplateLoader.Resolve(site, new Dictionary<string, JsonObject>(), "test");
    }

    [Fact]
    public async Task A_short_page_is_the_last_one()
    {
        var h = new Listing(45, giveTotal: false);
        var r = await new SiteScraper(new Factory(h), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(
            Site(new JsonObject { ["pageSize"] = 20, ["maxPages"] = 10 }), default);
        Assert.Equal(45, r.Jobs.Count);
        Assert.True(r.Complete);
        Assert.Equal(3, h.Pages); // 20 + 20 + 5: no fourth request just to find an empty page

        // A site that doesn't take the page size from the request keeps reading until an empty page (unless told).
        var fixedSize = new Listing(45, giveTotal: false);
        await new SiteScraper(new Factory(fixedSize), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(
            Site(new JsonObject { ["pageSize"] = 20, ["maxPages"] = 10 }, "https://jobs.example.com/list?page=${page}"), default);
        Assert.Equal(4, fixedSize.Pages);
        var told = new Listing(45, giveTotal: false);
        await new SiteScraper(new Factory(told), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(
            Site(new JsonObject { ["pageSize"] = 20, ["maxPages"] = 10, ["shortPageEnds"] = true }, "https://jobs.example.com/list?page=${page}"), default);
        Assert.Equal(3, told.Pages);
    }

    [Fact]
    public async Task A_quick_check_of_a_newest_first_listing_stops_at_known_jobs()
    {
        var pagination = new JsonObject { ["pageSize"] = 20, ["maxPages"] = 3, ["newestFirst"] = true };
        // Everything but the two newest jobs is known already.
        bool Known(JobPosting j) => j.Id is not ("j0" or "j1");

        var h = new Listing(500, giveTotal: true);
        var r = await new SiteScraper(new Factory(h), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(Site(pagination), default, Known);
        Assert.Equal(2, h.Pages); // page 1 has the new ones, page 2 has none: stop
        Assert.False(r.Complete);
        Assert.Contains(r.Jobs, j => j.Id == "j0");

        // Without the known jobs (a full read) it reads to its page limit.
        var full = new Listing(500, giveTotal: true);
        await new SiteScraper(new Factory(full), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(Site(pagination), default);
        Assert.Equal(3, full.Pages);

        // A listing that isn't newest-first never stops early.
        var unordered = new Listing(500, giveTotal: true);
        await new SiteScraper(new Factory(unordered), NullLogger<SiteScraper>.Instance).ScrapeFullAsync(
            Site(new JsonObject { ["pageSize"] = 20, ["maxPages"] = 3 }), default, Known);
        Assert.Equal(3, unordered.Pages);
    }

    [Fact]
    public async Task Detail_lookups_stop_at_the_cap_and_the_rest_keep_the_listings_values()
    {
        var h = new Listing(40, giveTotal: true);
        var site = Site(new JsonObject { ["pageSize"] = 20, ["maxPages"] = 5 }, detail: new JsonObject
        {
            ["url"] = "https://jobs.example.com/detail/${id}", ["fields"] = new JsonObject { ["posted"] = "posted" }, ["delayMs"] = 0,
        });
        var scraper = new SiteScraper(new Factory(h), NullLogger<SiteScraper>.Instance);
        var jobs = (await scraper.ScrapeFullAsync(site, default)).Jobs;
        var budget = new SiteScraper.DetailBudget(site.Detail!.MaxPerRun);
        var ready = await scraper.EnrichAsync(site, jobs, default, budget);
        Assert.Equal(25, h.Details);
        Assert.Equal(15, budget.Skipped);
        Assert.Equal(40, ready.Count);
    }
}
