using JobScraper.Companies;

namespace JobScraper.Tests;

public class DiagnosisTests
{
    [Fact]
    public void Says_how_a_board_was_found()
    {
        // Like Elevar Therapeutics' WordPress careers page: a Paylocity board in an iframe, and a Greenhouse link.
        var html = """
            <iframe loading="lazy" data-src="https://recruiting.paylocity.com/recruiting/jobs/All/da441eea-108a-4d6a-8a30-c1a243eda8a1/Elevar-Therapeutics-Inc"></iframe>
            <a class="btn" href="https://boards.greenhouse.io/acme"><span>View open positions</span></a>
            """;
        var found = BoardFinder.FromPage(new Uri("https://elevartx.com/elevar-careers/"), html);
        var pay = found.Single(c => c.Preset == "paylocity");
        Assert.Equal("embedded in the page, in an iframe", pay.Evidence);
        Assert.Equal("da441eea-108a-4d6a-8a30-c1a243eda8a1", pay.Vars["guid"]);
        Assert.Equal("linked from the page (“View open positions”)", found.Single(c => c.Preset == "greenhouse").Evidence);
    }

    [Theory]
    [InlineData("Elevar Therapeutics", "Careers at Elevar Therapeutics | Remote Oncology Jobs", "Elevar Therapeutics")]
    [InlineData(null, "Careers at Elevar Therapeutics | Remote Oncology Jobs", "Elevar Therapeutics")]
    [InlineData(null, "Acme Bio Careers", "Acme Bio")]
    [InlineData(null, "Careers | Acme Bio", "Acme Bio")]
    [InlineData(null, "Join our team - Globex", "Globex")]
    [InlineData(null, null, "Istobiologics")]
    public void Guesses_the_company_name(string? siteName, string? title, string expected) =>
        Assert.Equal(expected, CompanyDiagnosis.GuessCompany(siteName, title, new Uri("https://www.istobiologics.com/careers")));

    [Fact]
    public void Takes_the_name_from_the_logo_when_the_title_has_none()
    {
        // Isto Biologics' careers page is titled just "Careers"; its logo says who it is.
        var logo = CompanyDiagnosis.LogoName("<a href='/'><img src='/logo.svg' alt=\"Isto Biologics logo\"></a>");
        Assert.Equal("Isto Biologics", logo);
        Assert.Equal("Isto Biologics", CompanyDiagnosis.GuessCompany(null, "Careers", new Uri("https://www.istobiologics.com/careers"), logo));
    }

    [Fact]
    public void Notes_what_matters_about_the_page()
    {
        var notes = CompanyDiagnosis.PageNotes("""
            <p>To view open positions, please allow functional cookies.</p>
            <script>listing.values['listing_content_bucket-module-7'] = [ ];</script>
            """);
        Assert.Contains(notes, n => n.Contains("accept cookies"));
        Assert.Contains(notes, n => n.Contains("job list (in its code) is empty"));

        notes = CompanyDiagnosis.PageNotes("""
            <p>There are currently no open positions.</p>
            <script>var jobs = [{ title: "A" }, { title: 'B' }];</script>
            <script type="application/ld+json">{"@type": "JobPosting", "title": "A"}</script>
            """);
        Assert.Contains(notes, n => n.Contains("no openings right now"));
        Assert.Contains(notes, n => n.Contains("list of 2 entries with titles"));
        Assert.Contains(notes, n => n.Contains("1 job posting"));
        Assert.Empty(CompanyDiagnosis.PageNotes("<p>We are hiring!</p>"));
    }

    [Theory]
    [InlineData("<link href='/wp-content/themes/x.css'>", "WordPress")]
    [InlineData("<script src='//js.hs-scripts.com/1.js'></script>", "HubSpot")]
    [InlineData("<script id='__NEXT_DATA__'></script>", "Next.js")]
    [InlineData("<p>plain</p>", null)]
    public void Recognizes_what_the_page_is_built_with(string html, string? builder) => Assert.Equal(builder, CompanyDiagnosis.Builder(html));
}
