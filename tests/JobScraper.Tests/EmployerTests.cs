using System.Text.Json.Nodes;
using JobScraper.Companies;
using JobScraper.Data;
using JobScraper.Jobs;
using JobScraper.Templates;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

public sealed class EmployerTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jobscraper-emp-{Guid.NewGuid():N}.db");
    private readonly JobDb _db;

    public EmployerTests() => _db = new JobDb(_dbPath);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(_dbPath) + "*")) File.Delete(f);
    }

    private static Dictionary<string, JsonObject> Presets()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobScraper", "presets"))) dir = dir.Parent;
        return Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "JobScraper", "presets"), "*.json")
            .ToDictionary(Path.GetFileNameWithoutExtension, f => TemplateLoader.ParseSiteObject(File.ReadAllText(f)))!;
    }

    [Theory]
    [InlineData("greenhouse", """{"board":"stripe"}""", "https://boards.greenhouse.io/stripe")]
    [InlineData("workday", """{"tenant":"nvidia","wd":"wd5","site":"NVIDIAExternalCareerSite"}""", "https://nvidia.wd5.myworkdayjobs.com/NVIDIAExternalCareerSite")]
    [InlineData("ukg", """{"tenant":"AQU1000AQUE","board":"8a38"}""", "https://recruiting.ultipro.com/AQU1000AQUE/JobBoard/8a38")]
    [InlineData("successfactors", """{"host":"careers.apotex.com"}""", "https://careers.apotex.com/search/")]
    public void Presets_give_the_platforms_careers_page(string preset, string vars, string expected)
    {
        var t = TemplateLoader.Resolve(new JsonObject { ["name"] = "X", ["preset"] = preset, ["vars"] = JsonNode.Parse(vars) }, Presets(), "test");
        Assert.Equal(expected, t.CareersUrl);
    }

    [Fact]
    public void The_source_filter_tells_company_sites_from_job_searches()
    {
        var args = new List<(string, object?)>();
        Assert.Contains("via IS NULL", JobSql.Where(new JobFilter { Source = "direct" }, args, DateTime.UtcNow));
        Assert.Contains("via IS NOT NULL", JobSql.Where(new JobFilter { Source = "search" }, args, DateTime.UtcNow));
        Assert.Equal("", new JobFilter { Source = "nonsense" }.Normalized().Source);
    }

    [Fact]
    public void Employers_are_grouped_by_company_and_leave_out_companies_already_set_up()
    {
        var store = new JobStore(_db, NullLogger<JobStore>.Instance);
        JobPosting Job(string id, string title, string company, string loc) =>
            JobPosting.FromFields("Adzuna", "Adzuna", new Dictionary<string, string?> { ["id"] = id, ["title"] = title, ["company"] = company, ["location"] = loc, ["url"] = $"https://adzuna/{id}" });
        store.AddNew("Adzuna", [Job("1", "Lab Tech", "Globex", "Boston"), Job("2", "QA Lead", "Globex Corporation", "Boston"),
                                Job("3", "Engineer", "Initech", "Austin"), Job("4", "Scientist", "Stripe, Inc.", "SF")], via: "Adzuna");
        var snapshot = new CatalogSnapshot([new SiteEntry("Stripe", "Stripe", "greenhouse", true, null, "shipped", "stripe.json", false, new JsonObject(), null, null)], [], new Dictionary<string, JsonObject>());
        var employers = new Employers(_db);
        var list = employers.List(snapshot);
        Assert.Equal(["Globex", "Initech"], list.Select(e => e.Name).Order().ToArray()); // Stripe is set up as a company
        var globex = list.Single(e => e.Name == "Globex");
        Assert.Equal(2, globex.Jobs);
        Assert.Equal("Adzuna", globex.Via);

        employers.Save("Globex Corp.", "https://globex.example/careers", "test");
        var detail = employers.Detail("globex", snapshot)!;
        Assert.Equal("https://globex.example/careers", detail.Summary.CareersUrl);
        Assert.Equal(2, detail.Jobs.Count);
        Assert.Throws<CompanyException>(() => employers.Save("Globex", "not a url", null));
    }
}
