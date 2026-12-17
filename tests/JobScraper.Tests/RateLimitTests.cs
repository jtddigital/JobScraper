using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

[Collection("http statics")]
public class RateLimitTests
{
    [Theory]
    [InlineData("nvidia.wd5.myworkdayjobs.com", "myworkdayjobs.com")]
    [InlineData("pfizer.wd1.myworkdayjobs.com", "myworkdayjobs.com")]
    [InlineData("boards-api.greenhouse.io", "greenhouse.io")]
    [InlineData("careers.example.co.uk", "example.co.uk")]
    [InlineData("example.com", "example.com")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public void Sites_on_one_platform_share_a_group(string host, string group) => Assert.Equal(group, HostGroups.Key(host));

    [Fact]
    public void Retry_waits_follow_retry_after_or_grow_with_jitter()
    {
        Assert.Equal(TimeSpan.FromSeconds(7), SiteScraper.RetryWait(new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)), 1));
        Assert.Equal(TimeSpan.FromMinutes(2), SiteScraper.RetryWait(new RetryConditionHeaderValue(TimeSpan.FromHours(1)), 1));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var expected = SiteScraper.RetryBase.TotalSeconds * Math.Pow(2, attempt - 1);
            var waits = Enumerable.Range(0, 50).Select(_ => SiteScraper.RetryWait(null, attempt).TotalSeconds).ToList();
            Assert.All(waits, w => Assert.InRange(w, expected * 0.75, expected * 1.25));
            Assert.True(waits.Distinct().Count() > 1, "waits should be jittered");
        }
    }

    [Fact]
    public async Task Cloudflare_challenge_is_recognised_but_a_plain_429_is_not()
    {
        using var challenge = Challenge();
        Assert.True(await BotCheck.IsBotCheckAsync(challenge, default));
        // The page can still be read afterwards.
        Assert.Contains("_cf_chl_opt", await challenge.Content.ReadAsStringAsync());

        using var header = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
        header.Headers.Add("cf-mitigated", "challenge");
        Assert.True(await BotCheck.IsBotCheckAsync(header, default));

        using var plain = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":\"slow down\"}", Encoding.UTF8, "application/json") };
        Assert.False(await BotCheck.IsBotCheckAsync(plain, default));
    }

    [Fact]
    public void A_bot_check_pauses_the_platform_and_each_repeat_doubles_the_pause()
    {
        HostGroups.Reset();
        try
        {
            var first = HostGroups.Pause("acme.wd1.myworkdayjobs.com", botCheck: true, "test");
            Assert.Equal("myworkdayjobs.com", first.Platform);
            Assert.Equal(1, first.Strikes);
            Assert.InRange(first.UntilUtc - DateTime.UtcNow, TimeSpan.FromHours(1.9), TimeSpan.FromHours(2));
            Assert.NotNull(HostGroups.PausedFor("other.wd5.myworkdayjobs.com")); // every Workday company
            Assert.Null(HostGroups.PausedFor("boards-api.greenhouse.io"));

            // Refused again right after the pause ended: twice as long, up to a day.
            HostGroups.Restore([first with { UntilUtc = DateTime.UtcNow.AddMinutes(-1) }]);
            var second = HostGroups.Pause("acme.wd1.myworkdayjobs.com", botCheck: true, "test");
            Assert.Equal(2, second.Strikes);
            Assert.InRange(second.UntilUtc - DateTime.UtcNow, TimeSpan.FromHours(3.9), TimeSpan.FromHours(4));
            HostGroups.Restore([second with { UntilUtc = DateTime.UtcNow.AddMinutes(-1), Strikes = 9 }]);
            Assert.InRange(HostGroups.Pause("acme.wd1.myworkdayjobs.com", true, "test").UntilUtc - DateTime.UtcNow, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24));

            // A request that gets through after a pause forgets the refusals.
            HostGroups.Restore([second with { UntilUtc = DateTime.UtcNow.AddMinutes(-1) }]);
            HostGroups.Succeeded("acme.wd1.myworkdayjobs.com");
            Assert.Empty(HostGroups.All);
            Assert.Equal(1, HostGroups.Pause("acme.wd1.myworkdayjobs.com", true, "test").Strikes);

            // Plain rate limiting is a short pause that doesn't grow.
            HostGroups.Reset();
            var limited = HostGroups.Pause("boards-api.greenhouse.io", botCheck: false, "test");
            Assert.InRange(limited.UntilUtc - DateTime.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        }
        finally
        {
            HostGroups.Reset();
        }
    }

    [Fact]
    public async Task A_bot_check_is_not_retried_and_nothing_more_is_sent_to_the_platform()
    {
        HostGroups.Reset();
        try
        {
            var handler = new ChallengeHandler();
            var scraper = new SiteScraper(new Factory(handler), NullLogger<SiteScraper>.Instance);
            var site = Template("Acme", "https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs");

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => scraper.ScrapeFullAsync(site, default));
            Assert.Equal(1, handler.Calls); // no retries
            Assert.Contains("bot check", ex.Message);
            Assert.NotNull(HostGroups.PausedFor("acme.wd1.myworkdayjobs.com"));

            // Another Workday company while the pause lasts: not sent at all.
            var other = Template("Other", "https://other.wd5.myworkdayjobs.com/wday/cxs/other/Jobs/jobs");
            await Assert.ThrowsAsync<PlatformPausedException>(() => scraper.ScrapeFullAsync(other, default));
            Assert.Equal(1, handler.Calls);

            // Other platforms carry on.
            var fine = Template("Fine", "https://boards-api.greenhouse.io/v1/boards/fine/jobs");
            Assert.Empty((await scraper.ScrapeFullAsync(fine, default)).Jobs);
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            HostGroups.Reset();
        }
    }

    private static SiteTemplate Template(string name, string url) => TemplateLoader.Resolve(new JsonObject
    {
        ["name"] = name, ["type"] = "json", ["request"] = new JsonObject { ["url"] = url }, ["items"] = "jobs",
        ["fields"] = new JsonObject { ["id"] = "id", ["title"] = "title" },
    }, new Dictionary<string, JsonObject>(), "test");

    private static HttpResponseMessage Challenge() => new(HttpStatusCode.TooManyRequests)
    {
        Content = new StringContent("<html><head><title>Just a moment...</title></head><script>window._cf_chl_opt={}</script></html>", Encoding.UTF8, "text/html"),
    };

    /// <summary>Answers Workday hosts with Cloudflare's challenge page, anything else with an empty job list.</summary>
    private sealed class ChallengeHandler : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(request.RequestUri!.Host.EndsWith("myworkdayjobs.com")
                ? Challenge()
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"jobs\":[]}", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}

[CollectionDefinition("http statics", DisableParallelization = true)]
public class HttpStaticsCollection;
