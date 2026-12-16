using JobScraper.Data;
using JobScraper.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScraper.Tests;

/// <summary>The shared filter, run as SQL against a real (temporary) database.</summary>
public sealed class FilterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jobscraper-tests-" + Guid.NewGuid().ToString("n"));
    private readonly JobDb _db;

    public FilterTests()
    {
        _db = new JobDb(Path.Combine(_dir, "test.db"));
        var store = new JobStore(_db, NullLogger<JobStore>.Instance);
        store.AddNew("Acme", [
            new JobPosting { Site = "Acme", Id = "1", Title = "Senior IT Systems Engineer", Location = "Boston, MA", Url = "https://a/1", Posted = "Posted 2 Days Ago" },
            new JobPosting { Site = "Acme", Id = "2", Title = "Lab Technician", Location = "Remote, USA", Url = "https://a/2", Posted = "Posted 30+ Days Ago" },
            new JobPosting { Site = "Acme", Id = "3", Title = "IT Intern", Location = "Bangalore, India", Url = "https://a/3" },
            new JobPosting { Site = "Acme", Id = "4", Title = "Validation Manager", Company = "Acme Bio", Location = "Remote", Url = "https://a/4", Posted = "today" },
        ]);
        using var c = _db.Open();
        JobDb.Exec(c, "UPDATE jobs SET title_match = 'High' WHERE job_id IN ('1', '3')");
        JobDb.Exec(c, "UPDATE jobs SET title_match = 'Medium', shortlisted = 1, shortlist = 'x', analyzed_utc = '2026-12-15T00:00:00Z', resume_fit = 80 WHERE job_id = '4'");
    }

    private string[] Ids(JobFilter f)
    {
        var args = new List<(string, object?)>();
        var where = JobSql.Where(f, args, DateTime.UtcNow);
        using var c = _db.Open();
        using var cmd = JobDb.Command(c, $"SELECT job_id FROM jobs WHERE {where} ORDER BY job_id", null, [.. args]);
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read()) ids.Add(r.GetString(0));
        return [.. ids];
    }

    [Fact]
    public void TextConditionsMatchLikeTextCriteria()
    {
        Assert.Equal(["1", "3"], Ids(new JobFilter { Title = "IT" }));
        Assert.Equal(["1"], Ids(new JobFilter { Title = "IT", TitleNot = "intern" }));
        Assert.Equal(["1", "2", "4"], Ids(new JobFilter { Location = "remote, boston" }));
        Assert.Equal(["2", "4"], Ids(new JobFilter { Location = "remote", LocationNot = "india" }));
        Assert.Equal(["1"], Ids(new JobFilter { Title = "senior engineer" })); // every word of an alternative
        Assert.Equal(["4"], Ids(new JobFilter { Company = "acme bio" }));
        Assert.Equal(["1", "2", "3"], Ids(new JobFilter { CompanyNot = "bio" }));
        Assert.Equal(["2"], Ids(new JobFilter { Q = "lab remote" }));
    }

    [Fact]
    public void OtherConditions()
    {
        Assert.Equal(["1", "3"], Ids(new JobFilter { Matches = ["High"] }));
        Assert.Equal(["2"], Ids(new JobFilter { Matches = ["Unscreened"] }));
        Assert.Equal(["1", "4"], Ids(new JobFilter { PostedWithin = 7 }));             // "30+" and no date excluded
        Assert.Equal(["1", "3", "4"], Ids(new JobFilter { PostedWithin = 7, IncludeUndated = true }));
        Assert.Equal(["3"], Ids(new JobFilter { PostedUnknown = true }));
        Assert.Equal(["4"], Ids(new JobFilter { Starred = "yes" }));
        Assert.Equal(["4"], Ids(new JobFilter { MinResumeFit = 70 }));
        Assert.Equal(["1", "2", "3"], Ids(new JobFilter { Analyzed = false }));
        Assert.Equal(["1", "2", "3", "4"], Ids(new JobFilter { FoundWithin = 1, Posting = "open" }));
        Assert.Empty(Ids(new JobFilter { Posting = "removed" }));
    }

    [Fact]
    public void NewJobsAreNotRecordedTwice()
    {
        var store = new JobStore(_db, NullLogger<JobStore>.Instance);
        var again = store.AddNew("Acme", [new JobPosting { Site = "Acme", Id = "1", Title = "Senior IT Systems Engineer", Url = "https://a/1" }]);
        Assert.Empty(again);
        Assert.True(store.Known("acme").Contains(new JobPosting { Site = "Acme", Id = "4", Title = "anything" }));
        Assert.False(store.Known("Acme").Contains(new JobPosting { Site = "Acme", Id = "5", Title = "New" }));
    }

    [Fact]
    public void DescribeNamesTheConditions()
    {
        Assert.Equal("all jobs", new JobFilter().Describe());
        Assert.Equal("High+Medium, title IT, still posted", new JobFilter { Matches = ["medium", "High"], Title = "IT", Posting = "open" }.Describe());
        Assert.Equal("JobScraper - a b - 2026-12-15 1430.csv", JobExport.FileName("a/b", new DateTime(2026, 12, 15, 14, 30, 0)));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

/// <summary>Quoted words match whole words; salary text gives an annual estimate; sorts by several columns.</summary>
public class TextAndSalaryTests
{
    [Theory]
    [InlineData("\"er\"", "ER Nurse", true)]
    [InlineData("\"er\"", "Manager", false)]
    [InlineData("er", "Manager", true)]
    [InlineData("\"IT\"", "Senior IT Systems Engineer", true)]
    [InlineData("\"IT\"", "Digital Strategy", false)]
    [InlineData("\"vice president\", director", "VP and Vice  President of IT", true)]
    [InlineData("\"vice president\"", "Vice-Presidential Aide", false)]
    [InlineData("“er”", "ER Nurse", true)]
    public void QuotedTermsAreWholeWords(string filter, string value, bool expected) =>
        Assert.Equal(expected, TextCriteria.AnyOf(filter, value, emptyMatches: false));

    [Fact]
    public void ExcludingAQuotedWordKeepsLongerWords()
    {
        Assert.True(TextCriteria.Passes("", "\"er\"", "Engineering Manager"));
        Assert.False(TextCriteria.Passes("", "\"er\"", "ER Technician"));
        Assert.Equal(["\"a, b\"", "c"], TextCriteria.Alternatives("\"a, b\", c"));
        Assert.True(TextCriteria.AllWords("\"it\" remote", "IT lead\u0001Remote"));
        Assert.False(TextCriteria.AllWords("\"it\"", "Digital lead"));
    }

    [Theory]
    [InlineData("USD 100,000 - 150,000 per year", 125000)]
    [InlineData("$120K–$140K", 130000)]
    [InlineData("$95,000", 95000)]
    [InlineData("€60.000 - €80.000", 70000)]
    [InlineData("$45/hour", 93600)]
    [InlineData("$40 - $50 per hour", 93600)]
    [InlineData("8,000 per month", 96000)]
    [InlineData("$188,054.85 - $254,427.15 USD", 221241)]
    [InlineData("$130,000—$150,000 USD base", 140000)]
    [InlineData("Not stated", null)]
    [InlineData("", null)]
    public void SalaryEstimateIsTheMiddleOfTheRange(string text, int? expected) => Assert.Equal(expected, JobFields.SalaryEstimate(text));

    [Fact]
    public void SortsBySeveralColumns()
    {
        Assert.Equal("match:desc,title:asc", JobSql.NormalizeSort("match,title"));
        Assert.Equal("status:asc", JobSql.NormalizeSort("status", "asc"));
        Assert.Equal("none", JobSql.NormalizeSort("none"));
        Assert.Null(JobSql.NormalizeSort("nonsense"));
        Assert.Equal("id DESC", JobSql.OrderBy("none", null));
        Assert.StartsWith("(CASE status", JobSql.OrderBy("status:desc,title:asc", null));
        Assert.Contains("title COLLATE NOCASE ASC", JobSql.OrderBy("status:desc,title:asc", null));
    }

    [Fact]
    public void SameFiltersCompareEqual()
    {
        var a = new JobFilter { Matches = ["Medium", "High"], Title = " IT " };
        var b = new JobFilter { Matches = ["High", "Medium"], Title = "IT" };
        Assert.True(a.SameAs(b));
        Assert.False(a.SameAs(b with { Location = "remote" }));
        Assert.False(a.SameAs(null));
    }
}
