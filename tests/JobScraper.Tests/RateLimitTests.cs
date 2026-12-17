using System.Net;
using System.Net.Http.Headers;
using System.Text;
using JobScraper.Scraping;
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
        using var challenge = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("<html><head><title>Just a moment...</title></head><script>window._cf_chl_opt={}</script></html>", Encoding.UTF8, "text/html"),
        };
        Assert.True(await BotCheckFallbackHandler.IsBotCheckAsync(challenge, default));
        // The page can still be read afterwards.
        Assert.Contains("_cf_chl_opt", await challenge.Content.ReadAsStringAsync());

        using var header = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
        header.Headers.Add("cf-mitigated", "challenge");
        Assert.True(await BotCheckFallbackHandler.IsBotCheckAsync(header, default));

        using var plain = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":\"slow down\"}", Encoding.UTF8, "application/json") };
        Assert.False(await BotCheckFallbackHandler.IsBotCheckAsync(plain, default));
    }

    [Fact]
    public void Curl_gets_the_same_request_including_default_headers()
    {
        using var http = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        req.Headers.TryAddWithoutValidation("Referer", "https://acme.wd1.myworkdayjobs.com/en-US/Careers");
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        var args = BotCheckFallbackHandler.CurlArguments(req, hasBody: true, "/tmp/out");

        Assert.Equal("https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs", args[^1]);
        Assert.Contains("User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36", args);
        Assert.Contains("Referer: https://acme.wd1.myworkdayjobs.com/en-US/Careers", args);
        Assert.Contains("Content-Type: application/json; charset=utf-8", args);
        Assert.DoesNotContain(args, a => a.StartsWith("Accept-Encoding"));
        Assert.Equal("POST", args[args.IndexOf("--request") + 1]);
        Assert.Equal("@-", args[args.IndexOf("--data-binary") + 1]);
    }

    [Fact]
    public async Task A_bot_check_is_retried_with_curl_and_the_platform_then_goes_straight_to_curl()
    {
        if (OperatingSystem.IsWindows()) return; // the fake curl is a shell script
        BotCheckFallbackHandler.Reset();
        var dir = Directory.CreateTempSubdirectory("fakecurl").FullName;
        var log = Path.Combine(dir, "calls.log");
        var script = Path.Combine(dir, "curl");
        // Records its arguments and stdin, writes a JSON body to --output, and prints "200 application/json".
        File.WriteAllText(script, $$"""
            #!/bin/sh
            out=""
            prev=""
            for a in "$@"; do
              if [ "$prev" = "--output" ]; then out="$a"; fi
              prev="$a"
            done
            echo "ARGS $*" >> '{{log}}'
            if [ -n "$out" ]; then
              case "$*" in *--data-binary*) cat > '{{dir}}/stdin';; esac
              printf '{"total":1,"jobPostings":[]}' > "$out"
            fi
            printf '200 application/json'
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var previous = BotCheckFallbackHandler.CurlPath;
        BotCheckFallbackHandler.CurlPath = () => script;
        try
        {
            var inner = new ChallengeHandler();
            using var http = new HttpClient(new BotCheckFallbackHandler(NullLogger<BotCheckFallbackHandler>.Instance) { InnerHandler = inner });
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TestBrowser/1.0");

            using var first = await http.PostAsync("https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs",
                new StringContent("{\"offset\":0}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal("application/json", first.Content.Headers.ContentType?.MediaType);
            Assert.Contains("jobPostings", await first.Content.ReadAsStringAsync());
            Assert.Equal("{\"offset\":0}", File.ReadAllText(Path.Combine(dir, "stdin")));
            Assert.Equal(1, inner.Calls);

            // Another Workday tenant: straight to curl, .NET's client isn't tried again.
            using var second = await http.GetAsync("https://other.wd5.myworkdayjobs.com/wday/cxs/other/Jobs/job/1");
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(1, inner.Calls);
            var calls = File.ReadAllLines(log);
            Assert.Equal(2, calls.Length);
            Assert.Contains("User-Agent: TestBrowser/1.0", calls[0]);

            // A different platform still uses .NET's client first.
            using var third = await http.GetAsync("https://boards-api.greenhouse.io/v1/boards/acme/jobs");
            Assert.Equal(2, inner.Calls);
        }
        finally
        {
            BotCheckFallbackHandler.CurlPath = previous;
            BotCheckFallbackHandler.Reset();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Without_curl_the_challenge_is_passed_on()
    {
        BotCheckFallbackHandler.Reset();
        var previous = BotCheckFallbackHandler.CurlPath;
        BotCheckFallbackHandler.CurlPath = () => null;
        try
        {
            using var http = new HttpClient(new BotCheckFallbackHandler(NullLogger<BotCheckFallbackHandler>.Instance) { InnerHandler = new ChallengeHandler() });
            using var resp = await http.GetAsync("https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs");
            Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
        }
        finally
        {
            BotCheckFallbackHandler.CurlPath = previous;
        }
    }

    /// <summary>Answers Workday hosts with Cloudflare's challenge page, anything else with an empty JSON list.</summary>
    private sealed class ChallengeHandler : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (request.RequestUri!.Host.EndsWith("myworkdayjobs.com"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("<html><title>Just a moment...</title><script>window._cf_chl_opt={}</script></html>", Encoding.UTF8, "text/html"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
        }
    }
}

[CollectionDefinition("http statics", DisableParallelization = true)]
public class HttpStaticsCollection;
