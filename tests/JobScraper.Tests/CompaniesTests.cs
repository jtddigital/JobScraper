using JobScraper.Companies;

namespace JobScraper.Tests;

public class CompaniesTests
{
    [Theory]
    [InlineData("https://boards.greenhouse.io/stripe", "greenhouse", "board=stripe")]
    [InlineData("https://job-boards.greenhouse.io/acme/jobs/123", "greenhouse", "board=acme")]
    [InlineData("https://boards.greenhouse.io/embed/job_board?for=acme", "greenhouse", "board=acme")]
    [InlineData("jobs.lever.co/palantir", "lever", "company=palantir")]
    [InlineData("https://jobs.ashbyhq.com/openai/123", "ashby", "board=openai")]
    [InlineData("https://NVIDIA.wd5.myworkdayjobs.com/en-US/NVIDIAExternalCareerSite/job/x", "workday", "site=NVIDIAExternalCareerSite;tenant=nvidia;wd=wd5")]
    [InlineData("https://jobs.smartrecruiters.com/BoschGroup", "smartrecruiters", "company=BoschGroup")]
    [InlineData("https://apply.workable.com/slate-medicines/", "workable", "account=slate-medicines")]
    [InlineData("https://acme.bamboohr.com/careers", "bamboohr", "company=acme")]
    [InlineData("https://ats.rippling.com/arbor/jobs", "rippling", "board=arbor")]
    [InlineData("https://recruiting.paylocity.com/recruiting/jobs/All/8759d8d9-b6f5-49b5-b817-f3c4f69a25ed/ADC", "paylocity", "guid=8759d8d9-b6f5-49b5-b817-f3c4f69a25ed")]
    [InlineData("https://recruiting.ultipro.com/AQU1000AQUE/JobBoard/8a380b89-3c6f-4511-8697-2fe5c64de6ac/", "ukg", "board=8a380b89-3c6f-4511-8697-2fe5c64de6ac;tenant=AQU1000AQUE")]
    [InlineData("https://hcfa.fa.us2.oraclecloud.com/hcmUI/CandidateExperience/en/sites/CX/requisitions", "oracle", "host=hcfa.fa.us2.oraclecloud.com;site=CX")]
    public void RecognizesJobBoardUrls(string url, string preset, string vars)
    {
        var c = BoardFinder.ParseBoardUrl(url);
        Assert.NotNull(c);
        Assert.Equal(preset, c.Preset);
        Assert.Equal(vars, string.Join(";", c.Vars.OrderBy(v => v.Key).Select(v => $"{v.Key}={v.Value}")));
    }

    [Theory]
    [InlineData("https://www.example.com/careers")]
    [InlineData("https://boards.greenhouse.io/embed/job_app")]
    [InlineData("https://jobs.lever.co/")]
    public void IgnoresOtherUrls(string url) => Assert.Null(BoardFinder.ParseBoardUrl(url));

    [Fact]
    public void FindsBoardsLinkedFromAPage()
    {
        var html = """
            <a href="https://boards.greenhouse.io/acme">Open positions</a>
            <iframe src="https://boards.greenhouse.io/embed/job_board?for=acme"></iframe>
            <script>var u = "https:\/\/acme.wd1.myworkdayjobs.com\/External";</script>
            <a href="/about">About</a>
            """;
        var found = BoardFinder.FromPage(new Uri("https://acme.com/careers"), html);
        Assert.Equal(["greenhouse", "workday"], found.Select(c => c.Preset).Order().ToArray());
    }

    [Fact]
    public void RecognizesPlatformsOnTheCompanysOwnSite()
    {
        var phenom = BoardFinder.FromPage(new Uri("https://careers.ucb.com/global/en/search-results"), """<script>phApp = {"refNum":"UCB1GLOBAL"}</script>""");
        var p = Assert.Single(phenom);
        Assert.Equal("phenom", p.Preset);
        Assert.Equal("UCB1GLOBAL", p.Vars["refNum"]);
        Assert.Equal("global", p.Vars["country"]);
        Assert.Equal("careers.ucb.com", p.Vars["host"]);

        var sf = Assert.Single(BoardFinder.FromPage(new Uri("https://jobs.apotex.com/search/"), """<a class="jobTitle-link" href="/job/x/1/">X</a> rmkcdn"""));
        Assert.Equal("successfactors", sf.Preset);
        Assert.Equal("jobs.apotex.com", sf.Vars["host"]);
    }

    [Fact]
    public void GuessesBoardNamesFromTheCompanyName()
    {
        Assert.Equal(["acmebio", "acme-bio", "acme"], BoardFinder.GuessNames("Acme Bio, Inc."));
        Assert.Equal(["stripe"], BoardFinder.GuessNames("Stripe"));
        Assert.Empty(BoardFinder.GuessNames("Inc."));
    }
}
