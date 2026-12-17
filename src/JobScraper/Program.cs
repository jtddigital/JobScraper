using System.Net;
using JobScraper;
using JobScraper.Automation;
using JobScraper.Data;
using JobScraper.HomeAssistant;
using JobScraper.Jobs;
using JobScraper.Matching;
using JobScraper.Scraping;
using JobScraper.Templates;
using JobScraper.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

// Usage:
//   JobScraper                       run as a background service (console or Windows Service), with the web UI at
//                                    http://localhost:5080 (Ui section of appsettings.json)
//   JobScraper test <site|file.json> scrape one site once and print what the template extracted; writes nothing
//   JobScraper list                  list the sites that loaded, with any template errors
//   JobScraper screen-titles [--site S] [--days N] [--limit N] [--only-new] [--redo] [--dry-run]
//                                    rate job titles against your resume/context (AI) to help build the short list
//   JobScraper analyze [--site S] [--limit N] [--only-new] [--redo] [--dry-run]
//                                    analyze the jobs on your shortlist (AI)
//   JobScraper export [--view NAME | --all] [--columns all|table] [--out FILE]
//                                    write jobs to a CSV file (default: output/exports/, named after the view)
// Settings can be overridden on any command line as --Section:Key=value, e.g. --Ai:TitleModel=claude-haiku-5-5

string[] commands = ["test", "list", "screen-titles", "analyze", "export"];
var command = args.FirstOrDefault() is { } first && commands.Contains(first) ? first : null;

if (command is not null)
{
    // Commands have their own arguments; only "--Section:Key=value" overrides go to configuration for them.
    var cb = Host.CreateApplicationBuilder(args.Where(a => a.StartsWith("--") && a.Contains(':') && a.Contains('=')).ToArray());
    HomeAssistantApp.Configure(cb.Configuration);
    AddServices(cb.Services, cb.Configuration, cb.Environment);
    using var host = cb.Build();
    var rest = args.Skip(1).ToArray();
    return command switch
    {
        "test" => await Commands.TestAsync(host.Services, cb.Environment, rest.FirstOrDefault()),
        "list" => Commands.List(host.Services, cb.Environment),
        "screen-titles" => await AiCommands.ScreenTitlesAsync(host.Services, rest),
        "export" => await Commands.ExportAsync(host.Services, rest),
        _ => await AiCommands.AnalyzeAsync(host.Services, rest),
    };
}

// The service: the scraper plus the web UI. As a Windows Service the app folder is the content root.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
HomeAssistantApp.Configure(builder.Configuration);
var ui = builder.Configuration.GetSection(UiOptions.Section).Get<UiOptions>() ?? new UiOptions();
if (!ui.Enabled)
{
    var hb = Host.CreateApplicationBuilder(args);
    HomeAssistantApp.Configure(hb.Configuration);
    AddServices(hb.Services, hb.Configuration, hb.Environment);
    AddBackgroundServices(hb.Services);
    await hb.Build().RunAsync();
    return 0;
}

AddServices(builder.Services, builder.Configuration, builder.Environment);
AddBackgroundServices(builder.Services);
builder.Services.AddSingleton<JobBoard>();
builder.Services.AddSingleton<AiTaskManager>();
builder.WebHost.UseUrls(ui.Url);

var app = builder.Build();
WebUi.Map(app);
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("Web UI: {Url}", ui.Url));
await app.RunAsync();
return 0;

static void AddServices(IServiceCollection services, IConfiguration config, IHostEnvironment env)
{
    services.AddWindowsService(o => o.ServiceName = "JobScraper");
    services.Configure<ScraperOptions>(config.GetSection(ScraperOptions.Section));
    services.Configure<AiOptions>(config.GetSection(AiOptions.Section));

    services.AddHttpClient(SiteScraper.HttpClientName, (sp, http) =>
        {
            var o = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
            http.Timeout = TimeSpan.FromSeconds(o.RequestTimeoutSeconds);
            http.DefaultRequestHeaders.UserAgent.ParseAdd(o.UserAgent);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/html;q=0.9, */*;q=0.8");
            http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            // Offer HTTP/2 the way browsers and curl do (h2 first in the TLS handshake); sites without it get HTTP/1.1.
            http.DefaultRequestVersion = HttpVersion.Version20;
            http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        .AddHttpMessageHandler(sp => new BotCheckFallbackHandler(sp.GetRequiredService<ILogger<BotCheckFallbackHandler>>()));

    services.AddHttpClient(JobScraper.Companies.BoardFinder.HttpClientName, (sp, http) =>
        {
            http.Timeout = TimeSpan.FromSeconds(25);
            // JobScraper's own user agent, not a browser's: iCIMS's firewall challenges clients that claim to be a browser, and
            // finding a job board means reading its pages.
            http.DefaultRequestHeaders.UserAgent.ParseAdd(JobScraper.Companies.BoardFinder.UserAgent);
            http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/json;q=0.9,*/*;q=0.8");
            http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
    services.AddSingleton<TemplateLoader>();
    services.AddSingleton<JobScraper.Companies.SiteCatalog>();
    services.AddSingleton<JobScraper.Companies.SiteHealth>();
    services.AddSingleton<JobScraper.Companies.BoardFinder>();
    services.AddSingleton<JobScraper.Companies.CompanyAi>();
    services.AddSingleton<SiteScraper>();
    services.AddSingleton<ScraperStatus>();
    services.AddSingleton(sp =>
    {
        // The database; on its first start, the CSV and the other files next to it are imported once.
        var o = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
        var importLog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Import");
        // In the Home Assistant app: data copied over from the PC version is put in place first.
        HomeAssistantApp.ImportIfPresent(config, o, sp.GetRequiredService<IOptions<AiOptions>>().Value, p => ResolvePath(p, env), importLog);
        var db = new JobDb(ResolvePath(o.Database, env));
        var csv = Path.GetFullPath(ResolvePath(o.OutputCsv, env));
        LegacyImport.RunIfNeeded(db, Path.GetDirectoryName(csv)!, csv, importLog);
        return db;
    });
    services.AddSingleton<JobStore>();
    services.AddSingleton<SavedViews>();
    services.AddSingleton<JobExport>();
    services.AddSingleton<PostingFetcher>();
    services.AddSingleton<ProfileFiles>();
    services.AddSingleton<AiSettings>();
    services.AddSingleton<AnthropicCredentials>();
    services.AddTransient<JobAi>();
    services.AddSingleton<AiRunner>();
    services.AddSingleton<JobEvents>();
    services.AddSingleton<AutomationStore>();
    services.AddHttpClient(JobNotifier.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(15));
    services.AddHttpClient(HassApi.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(15));
    services.AddSingleton<HassApi>();
    services.AddSingleton<INotificationSender, HassNotificationSender>();
}

// The service's loops: the scraper, automatic title screening and webhook notifications (not used by the commands).
static void AddBackgroundServices(IServiceCollection services)
{
    services.AddHostedService<ScraperWorker>();
    services.AddSingleton<AutoScreener>();
    services.AddHostedService(sp => sp.GetRequiredService<AutoScreener>());
    services.AddSingleton<JobNotifier>();
    services.AddHostedService(sp => sp.GetRequiredService<JobNotifier>());
    services.AddSingleton<ScheduledExport>();
    services.AddHostedService(sp => sp.GetRequiredService<ScheduledExport>());
    services.AddHostedService<JobScraper.Diagnostics.MemoryTrimmer>();
    services.AddHostedService<HassSensors>();
}

static string ResolvePath(string p, IHostEnvironment env) => Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p);

static class Commands
{
    public static async Task<int> TestAsync(IServiceProvider sp, IHostEnvironment env, string? target)
    {
        if (target is null)
        {
            Console.Error.WriteLine("Usage: JobScraper test <site name | path\\to\\site.json | path\\to\\folder>");
            return 2;
        }

        var o = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
        var loader = sp.GetRequiredService<TemplateLoader>();
        var presets = Resolve(o.PresetsDirectory, env);

        if (Directory.Exists(target))
            return await TestFolderAsync(sp, loader.LoadAll(target, presets), o.MaxConcurrency);

        IReadOnlyList<SiteTemplate> sites;
        try
        {
            sites = File.Exists(target)
                ? loader.LoadFile(target, presets)
                : loader.LoadConfigured(o, p => Resolve(p, env))
                    .Where(s => s.Name.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Template error: {ex.Message}");
            return 1;
        }
        if (sites.Count == 0)
        {
            Console.Error.WriteLine($"No site named '{target}' (and no such file).");
            return 1;
        }

        var scraper = sp.GetRequiredService<SiteScraper>();
        var exit = 0;
        foreach (var site in sites)
        {
            Console.WriteLine($"=== {site.Name} ({site.Type}) {site.Request.Method} {site.Request.Url}");
            try
            {
                var jobs = await scraper.ScrapeAsync(site, CancellationToken.None);
                Console.WriteLine($"{jobs.Count} jobs extracted");
                IReadOnlyList<JobPosting> shown = jobs.Take(10).ToList();
                if (site.Detail is { } d)
                {
                    Console.WriteLine($"{jobs.Count(j => SiteScraper.NeedsDetail(j, d))} jobs need a detail lookup for {string.Join(", ", d.Fields.Keys)} " +
                                      "(made once per job, when it is recorded); looking up the ones shown");
                    shown = await scraper.EnrichAsync(site, shown, CancellationToken.None);
                }
                var now = DateTimeOffset.UtcNow;
                foreach (var j in shown)
                    Console.WriteLine($"  [{j.Id}] {j.Title} | {j.Location} | {j.Department} | {Age(j, now)}\n      {j.Url}");
                if (jobs.Count > 10) Console.WriteLine($"  ... and {jobs.Count - 10} more");

                foreach (var (field, empty) in EmptyFields(site, jobs))
                    Console.WriteLine($"  warning: '{field}' is empty for {empty}/{jobs.Count} jobs");
                foreach (var warning in PostedWarnings(site, jobs, now))
                    Console.WriteLine($"  warning: {warning}");
                if (jobs.Count == 0) exit = 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  FAILED: {ex.Message}");
                exit = 1;
            }
        }
        return exit;
    }

    /// <summary>Scrapes every site in a folder in parallel and prints one summary line per site.</summary>
    private static async Task<int> TestFolderAsync(IServiceProvider sp, IReadOnlyList<SiteTemplate> sites, int concurrency)
    {
        var scraper = sp.GetRequiredService<SiteScraper>();
        var failed = 0;
        Console.WriteLine($"Testing {sites.Count} sites...");
        await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, concurrency * 2) }, async (site, ct) =>
        {
            string line;
            try
            {
                var jobs = await scraper.ScrapeAsync(site, ct);
                var now = DateTimeOffset.UtcNow;
                var dated = jobs.Count(j => PostedAge.DaysSince(j.Posted, now) is { } days && !days.EndsWith('+'));
                var notes = new List<string> { $"dated {dated}/{jobs.Count}" };

                // Prove the detail lookup works by running it for two jobs that need it.
                if (site.Detail is { } d && jobs.Where(j => SiteScraper.NeedsDetail(j, d)).Take(2).ToList() is { Count: > 0 } sample)
                {
                    var enriched = await scraper.EnrichAsync(site, sample, ct);
                    var filled = enriched.Count(j => d.Fields.Keys.All(f => !string.IsNullOrEmpty(j.Get(f))) &&
                                                     (!d.Fields.ContainsKey("posted") || PostedAge.DaysSince(j.Posted, now) is { } v && !v.EndsWith('+')));
                    notes.Add(filled == sample.Count
                        ? $"+{jobs.Count(j => SiteScraper.NeedsDetail(j, d))} via detail (checked)"
                        : $"DETAIL LOOKUP FAILED ({filled}/{sample.Count})");
                }
                notes.AddRange(EmptyFields(site, jobs).Select(e => $"{e.Field} empty {e.Empty}"));
                notes.AddRange(PostedWarnings(site, jobs, now));
                line = jobs.Count == 0 ? $"ZERO  {site.Name}" : $"ok    {site.Name,-36} {jobs.Count,5} jobs  {string.Join(", ", notes)}";
                if (jobs.Count == 0) Interlocked.Increment(ref failed);
            }
            catch (Exception ex)
            {
                line = $"FAIL  {site.Name,-32} {ex.Message}";
                Interlocked.Increment(ref failed);
            }
            Console.WriteLine(line);
        });
        Console.WriteLine($"{sites.Count - failed}/{sites.Count} sites returned jobs");
        return failed == 0 ? 0 : 1;
    }

    // Posting dates are reported separately (see PostedWarnings and the "dated" count).
    private static IEnumerable<(string Field, int Empty)> EmptyFields(SiteTemplate site, IReadOnlyList<JobPosting> jobs) =>
        site.Fields.Keys
            .Where(field => !field.Equals("posted", StringComparison.OrdinalIgnoreCase))
            .Select(field => (field, jobs.Count(j => string.IsNullOrEmpty(j.Get(field)))))
            .Where(e => e.Item2 > 0);

    /// <summary>Posted values that are present but not understood, and missing dates no detail lookup will fill.</summary>
    private static IEnumerable<string> PostedWarnings(SiteTemplate site, IReadOnlyList<JobPosting> jobs, DateTimeOffset now)
    {
        var unparsed = jobs.Where(j => !string.IsNullOrWhiteSpace(j.Posted) && PostedAge.DaysSince(j.Posted, now) is null).ToList();
        if (unparsed.Count > 0) yield return $"posted not understood for {unparsed.Count} (e.g. '{unparsed[0].Posted}')";

        var detailFills = site.Detail is { } d && d.Fields.ContainsKey("posted");
        var missing = jobs.Count(j => string.IsNullOrWhiteSpace(j.Posted) && !(detailFills && SiteScraper.NeedsDetail(j, site.Detail!)));
        if (missing > 0) yield return $"no posting date for {missing}";
    }

    private static string Age(JobPosting j, DateTimeOffset now) =>
        PostedAge.DaysSince(j.Posted, now) is { } days ? $"{days} days ago ({j.Posted})" : j.Posted is null ? "posted ?" : $"posted '{j.Posted}' (not understood)";

    /// <summary>Writes a saved view (or all jobs) to a CSV file.</summary>
    public static async Task<int> ExportAsync(IServiceProvider sp, string[] args)
    {
        string? Opt(string name)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var views = sp.GetRequiredService<SavedViews>();
        var export = sp.GetRequiredService<JobExport>();
        ExportSpec spec;
        if (Opt("--view") is { } name)
        {
            if (views.Find(name) is not { } view)
            {
                Console.Error.WriteLine($"No saved view named \"{name}\". Saved views: " +
                                        (views.List() is { Count: > 0 } all ? string.Join(", ", all.Select(v => $"\"{v.Name}\"")) : "none yet (save one in the web UI)"));
                return 1;
            }
            spec = new ExportSpec { Source = "view", ViewId = view.Id };
        }
        else if (args.Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase))) spec = new ExportSpec { Source = "all" };
        else
        {
            Console.Error.WriteLine("Usage: JobScraper export --view \"name\" | --all [--columns all|table] [--out file.csv]");
            return 2;
        }
        if (Opt("--columns") is { } columns) spec = spec with { Columns = System.Text.Json.JsonSerializer.SerializeToElement(columns) };

        var plan = export.Resolve(spec, DateTime.Now);
        var db = sp.GetRequiredService<JobScraper.Data.JobDb>();
        var path = Path.GetFullPath(Opt("--out") ?? Path.Combine(Path.GetDirectoryName(db.FilePath)!, "exports", plan.FileName));
        var rows = await export.WriteFileAsync(plan, path, CancellationToken.None);
        Console.WriteLine($"{rows:N0} jobs ({plan.Description}), {plan.Columns.Count} columns, written to {path}");
        return 0;
    }

    public static int List(IServiceProvider sp, IHostEnvironment env)
    {
        var o = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
        var sites = sp.GetRequiredService<TemplateLoader>().LoadConfigured(o, p => Resolve(p, env));
        foreach (var s in sites)
            Console.WriteLine($"{(s.Enabled ? " " : "-")} {s.Name,-30} {s.Type,-5} every {s.IntervalMinutes ?? o.DefaultIntervalMinutes} min  {Path.GetFileName(s.SourceFile)}");
        return 0;
    }

    private static string Resolve(string p, IHostEnvironment env) => Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p);
}
