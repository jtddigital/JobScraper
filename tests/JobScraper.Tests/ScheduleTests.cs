namespace JobScraper.Tests;

public class ScheduleTests
{
    [Fact]
    public void Every_site_is_checked_at_most_twice_a_day()
    {
        var o = new ScraperOptions();
        Assert.Equal(720, o.IntervalFor(null));   // the default: every 12 hours
        Assert.Equal(720, o.IntervalFor(60));     // a site asking for hourly checks still gets 12 hours
        Assert.Equal(720, o.IntervalFor(180));
        Assert.Equal(1440, o.IntervalFor(1440));  // less often is fine
        Assert.Equal(5, new ScraperOptions { MinIntervalMinutes = 1 }.IntervalFor(5)); // tests opt out
    }
}
