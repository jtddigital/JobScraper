using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JobScraper.Companies;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Scraping;
using JobScraper.Templates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

[Collection("http statics")]
public class AdzunaTests
{
    [Theory]
    [InlineData("Fake Co, Inc.", "Fake Co")]
    [InlineData("Johnson & Johnson", "Johnson and Johnson")]
    [InlineData("Bristol-Myers Squibb Company", "Bristol Myers Squibb")]
    [InlineData("The Globex Corporation", "Globex")]
    public void Company_names_match_despite_punctuation_and_suffixes(string a, string b) => Assert.Equal(DuplicateJobs.CompanyKey(a), DuplicateJobs.CompanyKey(b));

    [Fact]
    public void Different_companies_dont_match() => Assert.NotEqual(DuplicateJobs.CompanyKey("Johnson Controls"), DuplicateJobs.CompanyKey("Johnson & Johnson"));

    [Theory]
    [InlineData("Boston, Suffolk County", "Boston, MA", true)]
    [InlineData("US-MA-Boston", "Boston, Massachusetts, United States", true)]
    [InlineData("Boston, MA", "Cambridge, MA", false)]
    [InlineData("Remote", "Remote", false)] // no city: decided by whether the company lists the title once
    public void Places_match_on_the_city(string a, string b, bool same) => Assert.Equal(same, DuplicateJobs.SamePlace(a, b));

    [Fact]
    public void Searches_round_trip_through_the_query_string()
    {
        var s = new AdzunaSearch("quality assurance", "intern", "Boston, MA", 50);
        Assert.Equal("what=quality%20assurance&what_exclude=intern&where=Boston%2C%20MA&distance=50", AdzunaSearches.ToQuery(s));
        Assert.Equal(s, AdzunaSearches.FromQuery(AdzunaSearches.ToQuery(s)));
    }

    private static string TempDb() => Path.Combine(Path.GetTempPath(), $"jobscraper-test-{Guid.NewGuid():N}.db");

    [Fact]
    public void The_key_comes_from_settings_else_the_Home_Assistant_options()
    {
        var dbPath = TempDb();
        var options = Path.Combine(Path.GetTempPath(), $"options-{Guid.NewGuid():N}.json");
        File.WriteAllText(options, """{ "adzuna_app_id": "ha-id", "adzuna_app_key": "ha-key-1234" }""");
        try
        {
            var db = new JobDb(dbPath);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HomeAssistant:OptionsFile"] = options }).Build();
            var keys = new AdzunaCredentials(db, config, null!);
            Assert.Equal(("ha-id", "ha-key-1234", AdzunaKeySource.HomeAssistant), keys.Resolve());
            Assert.Equal("1234", keys.Status().KeyLast4);
            keys.Save("my-id", "my-key-5678");
            Assert.Equal(AdzunaKeySource.Settings, keys.Resolve().Source);
            var sent = keys.Authorize(new Uri("https://api.adzuna.com/v1/api/jobs/us/search/1?what=qa"));
            Assert.Equal("https://api.adzuna.com/v1/api/jobs/us/search/1?what=qa&app_id=my-id&app_key=my-key-5678", sent.ToString());
            keys.Remove();
            Assert.Equal(AdzunaKeySource.HomeAssistant, keys.Resolve().Source);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(options);
            foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(dbPath)!, Path.GetFileName(dbPath) + "*")) File.Delete(f);
        }
    }

    private sealed class Refusing : HttpMessageHandler
    {
        public Uri? Sent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"exception\":\"AUTH_FAIL\"}", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    [Fact]
    public async Task The_key_is_sent_but_never_in_an_error()
    {
        var dbPath = TempDb();
        try
        {
            var db = new JobDb(dbPath);
            var keys = new AdzunaCredentials(db, new ConfigurationBuilder().Build(), null!);
            keys.Save("my-id", "secret-key-9999");
            var h = new Refusing();
            var scraper = new SiteScraper(new Factory(h), NullLogger<SiteScraper>.Instance, keys);
            var preset = TemplateLoader.ParseSiteObject(File.ReadAllText(Preset("adzuna")));
            var site = TemplateLoader.Resolve(new JsonObject
            {
                ["name"] = "Adzuna", ["preset"] = "adzuna", ["request"] = new JsonObject { ["partitions"] = new JsonArray("what=qa") },
            }, new Dictionary<string, JsonObject> { ["adzuna"] = preset }, "test");
            Assert.True(site.Aggregator);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => scraper.ScrapeFullAsync(site, default));
            Assert.Contains("app_key=secret-key-9999", h.Sent!.Query);
            Assert.DoesNotContain("secret-key", ex.Message);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(dbPath)!, Path.GetFileName(dbPath) + "*")) File.Delete(f);
        }
    }

    private static string Preset(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "presets"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "JobScraper", "presets", name + ".json");
    }

    [Fact]
    public void Adzuna_results_are_read_with_highlights_removed()
    {
        var site = TemplateLoader.Resolve(new JsonObject { ["name"] = "Adzuna", ["preset"] = "adzuna" },
            new Dictionary<string, JsonObject> { ["adzuna"] = TemplateLoader.ParseSiteObject(File.ReadAllText(Preset("adzuna"))) }, "test");
        var json = """
            {"count":1,"results":[{"id":"4711","title":"Senior <strong>Quality</strong> Engineer","company":{"display_name":"Initech &amp; Co"},
            "location":{"display_name":"Austin, Travis County"},"category":{"label":"Engineering Jobs"},"created":"2026-12-18T10:00:00Z",
            "redirect_url":"https://www.adzuna.com/land/ad/4711"}]}
            """;
        var item = PageParsers.For(site).Parse(json, new Uri("https://api.adzuna.com/"), site).Items.Single();
        Assert.Equal("Senior Quality Engineer", item["title"]);
        Assert.Equal("Initech & Co", item["company"]);
        Assert.Equal("Austin, Travis County", item["location"]);
        Assert.Equal("https://www.adzuna.com/land/ad/4711", item["url"]);
        Assert.Equal("2026-12-18", item["posted"]);
    }
}
