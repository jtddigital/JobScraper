using System.Text.Json;
using JobScraper.Automation;
using JobScraper.Jobs;

namespace JobScraper.Tests;

/// <summary>What each service receives: the automation's name in every notification, the job line first.</summary>
public class NotificationFormatTests
{
    private static readonly NotifyJob Job = new("Senior IT Architect, Veeva", "Biogen", "Remote, USA", "https://example.com/jobs/1", "High",
        "IT architecture in pharma", "Biogen", "3", "2026-12-15T10:00:00Z");

    private static JobAutomation Auto(string service, string url = "https://example.com/hook") => new()
    {
        Id = 7, Name = "IT jobs near Boston", Enabled = true, Service = service, Url = url, Token = "tok", UserKey = "user",
    };

    private static async Task<JsonElement> Body(HttpRequestMessage r) => JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task HomeAssistantAndWebhookKeepTitleMessageUrlAndAddTheAutomation()
    {
        foreach (var service in new[] { "homeassistant", "webhook" })
        {
            var a = Auto(service);
            var m = JobNotifier.Compose(a, "new_job", [Job]);
            using var r = JobNotifier.BuildRequest(a, m);
            var b = await Body(r);
            Assert.Equal("https://example.com/hook", r.RequestUri!.ToString());
            Assert.Equal("High match: Senior IT Architect, Veeva", b.GetProperty("title").GetString());
            Assert.Equal("Biogen · Remote, USA\nIT architecture in pharma", b.GetProperty("message").GetString());
            Assert.Equal("https://example.com/jobs/1", b.GetProperty("url").GetString());
            Assert.Equal("IT jobs near Boston", b.GetProperty("automation").GetString());
            Assert.Equal(7, b.GetProperty("automationId").GetInt64());
            Assert.Equal("new_job", b.GetProperty("event").GetString());
            Assert.Equal(1, b.GetProperty("count").GetInt32());
            Assert.Equal("Biogen", b.GetProperty("job").GetProperty("company").GetString());
        }
    }

    [Fact]
    public async Task NtfyTitleIsTheNameAndTheMessageStartsWithTheJobLine()
    {
        var a = Auto("ntfy", "https://ntfy.sh/my-topic");
        using var r = JobNotifier.BuildRequest(a, JobNotifier.Compose(a, "new_job", [Job]));
        var b = await Body(r);
        Assert.Equal("https://ntfy.sh/", r.RequestUri!.ToString());
        Assert.Equal("my-topic", b.GetProperty("topic").GetString());
        Assert.Equal("IT jobs near Boston", b.GetProperty("title").GetString());
        Assert.Equal("High match: Senior IT Architect, Veeva\nBiogen · Remote, USA\nIT architecture in pharma", b.GetProperty("message").GetString());
        Assert.Equal("https://example.com/jobs/1", b.GetProperty("click").GetString());
        Assert.Equal("Bearer", r.Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task PushcutTitleIsTheName()
    {
        var a = Auto("pushcut");
        using var r = JobNotifier.BuildRequest(a, JobNotifier.Compose(a, "new_job", [Job]));
        var b = await Body(r);
        Assert.Equal("IT jobs near Boston", b.GetProperty("title").GetString());
        Assert.StartsWith("High match: Senior IT Architect, Veeva\nBiogen", b.GetProperty("text").GetString());
        Assert.Equal("https://example.com/jobs/1", b.GetProperty("defaultAction").GetProperty("url").GetString());
    }

    [Fact]
    public async Task PushoverTitleIsTheName()
    {
        var a = Auto("pushover");
        using var r = JobNotifier.BuildRequest(a, JobNotifier.Compose(a, "new_job", [Job]));
        var form = (await r.Content!.ReadAsStringAsync()).Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        Assert.Equal(AutomationStore.PushoverApi, r.RequestUri!.ToString());
        Assert.Equal("IT jobs near Boston", form["title"]);
        Assert.StartsWith("High match: Senior IT Architect, Veeva\nBiogen", form["message"]);
        Assert.Equal("https://example.com/jobs/1", form["url"]);
    }

    [Fact]
    public async Task IftttValue1IsTheNameValue2TheJobValue3TheLink()
    {
        var a = Auto("ifttt");
        using var r = JobNotifier.BuildRequest(a, JobNotifier.Compose(a, "new_job", [Job]));
        var b = await Body(r);
        Assert.Equal("IT jobs near Boston", b.GetProperty("value1").GetString());
        Assert.Equal("High match: Senior IT Architect, Veeva\nBiogen · Remote, USA\nIT architecture in pharma", b.GetProperty("value2").GetString());
        Assert.Equal("https://example.com/jobs/1", b.GetProperty("value3").GetString());
    }

    [Fact]
    public void SummaryLineCountsTheJobs()
    {
        var m = JobNotifier.Compose(Auto("webhook"), "new_jobs", [Job, Job with { Title = "Validation Lead", TitleMatch = "Medium" }]);
        Assert.Equal("2 new job matches", m.Title);
        Assert.StartsWith("1 High, 1 Medium: Senior IT Architect, Veeva (Biogen); Validation Lead (Biogen)", m.Message);
        Assert.StartsWith("2 new job matches\n", m.Body);
    }
}

/// <summary>Settings saved by earlier versions become an automation with the same conditions.</summary>
public class AutomationMigrationTests
{
    [Fact]
    public void WebhookSettingsBecomeAnAutomation()
    {
        var w = new WebhookSettings
        {
            Enabled = true, Service = "homeassistant", Url = "http://ha/api/webhook/x", Matches = ["High"], Summary = true,
            SinceUtc = new DateTime(2026, 12, 15, 22, 26, 11, DateTimeKind.Utc),
            Filter = new NotifyFilter { Title = "IT", LocationExclude = "India", PostedWithinDays = 7, IncludeUndated = true, MinResumeFit = 60 },
        };
        var a = AutomationStore.FromWebhook(w);
        Assert.True(a.Enabled);
        Assert.Equal(["High"], a.Criteria.Matches);
        Assert.Equal("IT", a.Criteria.Title);
        Assert.Equal("India", a.Criteria.LocationNot);
        Assert.Equal(7, a.Criteria.PostedWithin);
        Assert.True(a.Criteria.IncludeUndated);
        Assert.Equal(60, a.Criteria.MinResumeFit);
        Assert.True(a.Summary);
        Assert.Equal(w.SinceUtc, a.SinceUtc);
        Assert.False(a.EveryNewJob);
        Assert.True(AutomationStore.FromWebhook(w with { EveryNewJob = true }).EveryNewJob);
    }

    [Fact]
    public void ProblemsAreExplained()
    {
        Assert.Null(AutomationStore.Problem(AutomationStore.Normalize(new JobAutomation { Name = "x", Service = "ntfy", Url = "https://ntfy.sh/t" })));
        Assert.NotNull(AutomationStore.Problem(AutomationStore.Normalize(new JobAutomation { Name = "x", Service = "ntfy", Url = "https://ntfy.sh/" })));
        Assert.NotNull(AutomationStore.Problem(AutomationStore.Normalize(new JobAutomation { Name = "x", Service = "pushover" })));
        Assert.NotNull(AutomationStore.Problem(AutomationStore.Normalize(new JobAutomation { Name = "x", Service = "hass" })));
        Assert.Null(AutomationStore.Problem(AutomationStore.Normalize(new JobAutomation { Name = "x", Service = "hass", NotifyAction = "notify.mobile_app_x" })));
    }
}
