using System.Text.Json;
using JobScraper.Automation;
using JobScraper.Jobs;
using JobScraper.Matching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace JobScraper.Web;

/// <summary>Settings for the web UI (appsettings.json, section "Ui").</summary>
public sealed class UiOptions
{
    public const string Section = "Ui";

    public bool Enabled { get; set; } = true;

    /// <summary>Where to listen. Keep it on localhost: the UI has no login, it is meant for this machine only.</summary>
    public string Url { get; set; } = "http://localhost:5080";

    /// <summary>
    /// "local" (the default): only requests for localhost are answered. "ingress" (the Home Assistant app): only requests
    /// from Home Assistant's ingress proxy (<see cref="IngressProxy"/>) are answered; Home Assistant handles the login.
    /// </summary>
    public string Mode { get; set; } = "local";

    /// <summary>The address Home Assistant's ingress proxy connects from.</summary>
    public string IngressProxy { get; set; } = "172.30.32.2";
}

public sealed record ShortListRequest(string[] Keys, bool On);

/// <summary>"applied", "rejected" (not interested), or "" to clear.</summary>
public sealed record StatusRequest(string[] Keys, string? Status);

public sealed record ExportSettingsRequest(bool Enabled);

public sealed record AutoScreenRequest(bool AutoScreen);

/// <summary>An API key sent from the Settings panel (to save, or to check before saving). Never sent back.</summary>
public sealed record KeyRequest(string? Key);

public sealed record EnableRequest(bool Enabled);

public sealed record ViewSaveRequest(long? Id, string? Name, JobFilter? Filter, string? Sort, string? Dir, string[]? Columns);

/// <summary>
/// <c>kind</c> is "titles" (screen titles) or "analyze". <c>Keys</c> picks specific jobs to analyze. <c>OnlyNew</c> skips
/// jobs with results from an earlier version of the resume or context.
/// </summary>
public sealed record AiRequest(string Kind, string? Site, int? Days, int? Limit, bool Redo, string[]? Keys, bool OnlyNew = false,
    string? PostingText = null);

/// <summary>New context text; <c>BaseSha</c> is the version the editor started from (to tell when the file changed meanwhile).</summary>
public sealed record ContextSaveRequest(string? Text, string? BaseSha);

public sealed record RestoreRequest(string Id);

/// <summary>The web UI: a static page (wwwroot) plus a small JSON API over the jobs database and the AI runner.</summary>
public static class WebUi
{
    /// <summary>Header the page sends with every change; other websites cannot add it to a request without a CORS grant.</summary>
    private const string CsrfHeader = "X-JobScraper";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app)
    {
        var ui = app.Configuration.GetSection(UiOptions.Section).Get<UiOptions>() ?? new UiOptions();
        var ingress = ui.Mode.Equals("ingress", StringComparison.OrdinalIgnoreCase);
        var proxy = System.Net.IPAddress.Parse(ui.IngressProxy);
        app.Use((ctx, next) => ingress ? IngressOnly(ctx, next, proxy) : LocalOnly(ctx, next));
        app.UseDefaultFiles();
        // The page's files are checked on every load (cheap: unchanged files answer 304), so an update is never hidden
        // behind a cached old app.js.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });

        var api = app.MapGroup("/api");

        api.MapGet("/stats", (JobBoard board) => Results.Ok(board.Stats()));
        api.MapGet("/scraper", (ScraperStatus status) => Results.Ok(status.ToDto()));
        if (Environment.GetEnvironmentVariable("JOBSCRAPER_DIAG") == "1")
            api.MapGet("/debug/memory", (bool? collect) =>
            {
                if (collect == true)
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
                return Results.Ok(ScraperStatus.Memory());
            });
        api.MapGet("/sites", (JobBoard board) => Results.Ok(board.Sites()));
        CompaniesApi.Map(api);
        AdzunaApi.Map(api);
        ScheduleApi.Map(api);
        api.MapGet("/jobs", (JobBoard board, [AsParameters] JobQuery q) =>
        {
            var (total, items) = board.Query(q);
            return Results.Ok(new { total, page = Math.Max(1, q.Page ?? 1), pageSize = Math.Clamp(q.PageSize ?? 50, 1, 500), items });
        });
        api.MapGet("/job", (JobBoard board, string key) => board.Detail(key) is { } d ? Results.Ok(d) : Results.NotFound());

        // CSV export: the current view, a saved view, all jobs or a custom filter; streamed, Excel-safe.
        api.MapGet("/export/columns", (JobExport export) => Results.Ok(new { all = export.ColumnNames(), table = JobExport.TableColumns }));
        api.MapPost("/export/plan", (JobExport export, ExportSpec spec) =>
        {
            try
            {
                var plan = export.Resolve(spec, DateTime.Now);
                return Results.Ok(new { fileName = plan.FileName, description = plan.Description, columns = plan.Columns, count = export.Count(plan.Filter) });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        api.MapGet("/export", async (HttpContext ctx, JobExport export, string spec, CancellationToken ct) =>
        {
            ExportPlan plan;
            try
            {
                plan = export.Resolve(JsonSerializer.Deserialize<ExportSpec>(spec, WebJson) ?? new ExportSpec(), DateTime.Now);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync(ex.Message, ct);
                return;
            }
            ctx.Response.ContentType = "text/csv; charset=utf-8";
            var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(plan.FileName);
            ctx.Response.Headers.ContentDisposition = disposition.ToString();
            await export.WriteAsync(plan, ctx.Response.Body, ct);
        });
        api.MapGet("/export/settings", (ScheduledExport scheduled) => Results.Ok(scheduled.Status()));
        api.MapPost("/export/settings", async (ScheduledExport scheduled, ExportSettingsRequest req, CancellationToken ct) =>
        {
            scheduled.SetEnabled(req.Enabled);
            if (req.Enabled) await scheduled.RunOnceAsync(ct);
            return Results.Ok(scheduled.Status());
        });

        // Saved views (named filter sets) for the table, the export and automations.
        api.MapGet("/views", (SavedViews views) => Results.Ok(views.List()));
        api.MapPost("/views", (SavedViews views, ViewSaveRequest req) =>
        {
            try
            {
                return Results.Ok(views.Save(req.Id, req.Name, req.Filter, req.Sort, req.Dir, req.Columns));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        api.MapPost("/views/{id:long}/delete", (SavedViews views, long id) => views.Delete(id) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        api.MapPost("/shortlist", (JobBoard board, ShortListRequest req) =>
        {
            try
            {
                return Results.Ok(new { changed = board.SetShortList(req.Keys, req.On) });
            }
            catch (Exception ex) when (JobBoard.IsBusy(ex))
            {
                return Results.Conflict(new { error = "The database is busy; try again in a moment." });
            }
        });

        api.MapPost("/status", (JobBoard board, StatusRequest req) =>
        {
            try
            {
                return Results.Ok(new { changed = board.SetStatus(req.Keys, req.Status ?? "") });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/ai/profile", (AiRunner runner) =>
        {
            try
            {
                var s = runner.Open();
                return Results.Ok(new
                {
                    ready = true, resume = s.Profile.Resume.FileName, context = s.Profile.Context?.FileName,
                    titleModel = s.Options.TitleModel, model = s.Options.Model,
                });
            }
            catch (AiSetupException ex)
            {
                return Results.Ok(new { ready = false, error = ex.Message });
            }
        });

        // What a run would do and cost; nothing is sent.
        // A job's description as Markdown for the Analyze dialog (saved, or read from the site); no AI calls.
        api.MapGet("/posting", async (AiRunner runner, string key, bool? refresh, CancellationToken ct) =>
        {
            var (p, savedUtc) = await runner.DescriptionAsync(key, refresh == true, ct);
            return Results.Ok(new { markdown = p.Text, source = p.Source, problem = p.Problem, rateLimited = p.RateLimited, savedUtc });
        });

        api.MapPost("/ai/plan", (AiRunner runner, AiRequest req) => Plan(runner, req, (_, summary) => Results.Ok(summary), alternatives: true));

        api.MapPost("/ai/run", (AiRunner runner, AiTaskManager tasks, AutoScreener screener, AiRequest req) => Plan(runner, req, (plan, summary) =>
        {
            if (summary.Items == 0) return Results.BadRequest(new { error = "Nothing to do: everything selected already has results." });
            if (screener.Running)
                return Results.Conflict(new { error = "New titles are being screened automatically right now. Try again in a minute." });
            try
            {
                var task = plan switch
                {
                    (AiSession s, TitlePlan p) => tasks.Start("titles", $"Screening {p.Titles.Count:N0} titles",
                        (t, ct) => runner.ScreenTitlesAsync(s, p, t, ct)),
                    (AiSession s, AnalysisPlan p) => tasks.Start("analyze", p.Jobs.Count == 1 ? $"Analyzing {p.Jobs[0].Title}" : $"Analyzing {p.Jobs.Count} jobs",
                        // Pasted posting text applies only to analyzing one job.
                        (t, ct) => runner.AnalyzeAsync(s, p, t, ct, p.Jobs.Count == 1 ? req.PostingText : null)),
                    _ => throw new InvalidOperationException(),
                };
                return Results.Ok(task.ToDto());
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }));

        api.MapGet("/ai/task", (AiTaskManager tasks) => tasks.Current is { } t ? Results.Ok(t.ToDto()) : Results.Ok(new { state = "idle" }));

        // What happens when new jobs are found: automatic title screening and the automations (notifications).
        api.MapGet("/automation", (AutomationStore store, AutoScreener screener, JobNotifier notifier) =>
            Results.Ok(AutomationState(store, screener, notifier)));
        api.MapPost("/automation/screen", (AutomationStore store, AutoScreener screener, JobNotifier notifier, AutoScreenRequest req) =>
            Guarded(() => store.SetAutoScreen(req.AutoScreen), store, screener, notifier));
        api.MapPost("/automations", (AutomationStore store, AutoScreener screener, JobNotifier notifier, JobAutomation req) =>
            Guarded(() => store.Save(req), store, screener, notifier));
        api.MapPost("/automations/{id:long}/duplicate", (AutomationStore store, AutoScreener screener, JobNotifier notifier, long id) =>
            Guarded(() => store.Duplicate(id), store, screener, notifier));
        api.MapPost("/automations/{id:long}/enable", (AutomationStore store, AutoScreener screener, JobNotifier notifier, long id, EnableRequest req) =>
            Guarded(() => store.SetEnabled(id, req.Enabled), store, screener, notifier));
        api.MapPost("/automations/{id:long}/delete", (AutomationStore store, AutoScreener screener, JobNotifier notifier, long id) =>
            Guarded(() => store.Delete(id), store, screener, notifier));
        api.MapGet("/ha/notify-actions", async (HomeAssistant.HassApi hass, CancellationToken ct) =>
        {
            if (!hass.Available) return Results.Ok(new { actions = Array.Empty<object>(), error = "Only in the Home Assistant app." });
            try
            {
                return Results.Ok(new { actions = await hass.NotifyActionsAsync(ct) });
            }
            catch (HttpRequestException ex)
            {
                return Results.Ok(new { actions = Array.Empty<object>(), error = $"Couldn't ask Home Assistant: {ex.Message}" });
            }
        });
        api.MapGet("/automations/{id:long}/history", (JobNotifier notifier, long id) => Results.Ok(notifier.History(id)));
        api.MapPost("/automations/preview", (JobNotifier notifier, AutomationStore store, JobAutomation req) =>
        {
            try
            {
                return Results.Ok(notifier.Preview(store.Resolve(req), 7));
            }
            catch (SettingsException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        api.MapPost("/automations/test", async (JobNotifier notifier, JobAutomation req, CancellationToken ct) =>
        {
            var (ok, message) = await notifier.SendTestAsync(req, ct);
            return Results.Ok(new { ok, message });
        });

        // Settings: the Anthropic API key (write-only: only whether it's set and its last 4 characters come back) and the AI models.
        api.MapGet("/settings", (AnthropicCredentials keys, AiSettings ai) => Results.Ok(SettingsState(keys, ai)));
        api.MapPost("/settings/api-key", (AnthropicCredentials keys, AiSettings ai, KeyRequest req) =>
            KeyGuard(() => keys.Save(req.Key), keys, ai));
        api.MapPost("/settings/api-key/remove", (AnthropicCredentials keys, AiSettings ai) => KeyGuard(keys.Remove, keys, ai));
        api.MapPost("/settings/api-key/check", async (AnthropicCredentials keys, KeyRequest req, CancellationToken ct) =>
        {
            var r = await keys.CheckAsync(req.Key, ct);
            return Results.Ok(new { ok = r.Ok, message = r.Message, models = r.Models, source = SourceName(r.Source) });
        });
        api.MapPost("/settings/ai", (AnthropicCredentials keys, AiSettings ai, AiSettings.Overrides req) => KeyGuard(() => ai.Save(req), keys, ai));

        // The resume and context files, with their version history.
        var profile = api.MapGroup("/profile");
        profile.MapGet("", (ProfileFiles files) => Guard(() => Results.Ok(new
        {
            resume = files.State(ProfileFiles.Resume), context = files.State(ProfileFiles.Context),
            maxResumeBytes = ProfileFiles.MaxResumeBytes, maxContextChars = ProfileFiles.MaxContextChars,
        })));
        profile.MapPost("/resume", async (HttpRequest request, ProfileFiles files, string name, CancellationToken ct) =>
        {
            // The page sends the file itself as the body (not a form), with its name in the query string.
            var bytes = request.ContentLength > ProfileFiles.MaxResumeBytes ? null : await ReadBody(request, ProfileFiles.MaxResumeBytes, ct);
            return bytes is null
                ? Results.Json(new { error = $"That file is too big; the limit is {ProfileFiles.MaxResumeBytes / 1048576} MB." }, statusCode: StatusCodes.Status413PayloadTooLarge)
                : Guard(() => Results.Ok(files.SaveResume(name, bytes)));
        });
        profile.MapPost("/context", (ProfileFiles files, ContextSaveRequest req) => Guard(() => Results.Ok(files.SaveContext(req.Text ?? "", req.BaseSha))));
        profile.MapGet("/context/example", (ProfileFiles files) => Guard(() => Results.Ok(new { text = files.ContextExample() })));
        profile.MapPost("/{kind}/restore", (ProfileFiles files, string kind, RestoreRequest req) =>
            ProfileFiles.IsKind(kind) ? Guard(() => Results.Ok(files.Restore(kind, req.Id))) : Results.NotFound());
        profile.MapGet("/{kind}/versions/{id}/text", (ProfileFiles files, string kind, string id) =>
            files.Find(kind, id) is { } f ? Guard(() => Results.Ok(new { text = ProfileFiles.TextOf(f.Version, f.Path) })) : Results.NotFound());
        profile.MapGet("/{kind}/versions/{id}/file", (ProfileFiles files, string kind, string id) =>
            files.Find(kind, id) is { } f ? Results.File(f.Path, ContentType(f.Version.Extension), f.Version.FileName) : Results.NotFound());
        api.MapPost("/ai/cancel", (AiTaskManager tasks) =>
        {
            tasks.Current?.Cancel.Cancel();
            return Results.Ok(new { cancelled = tasks.Current is { State: "running" } });
        });
    }

    /// <summary>The same run limited to jobs without results from an earlier version of the resume or context.</summary>
    private sealed record PlanOption(int Items, int Requests, double? LowUsd, double? HighUsd, string[] Sample);

    /// <summary><c>Earlier</c>: planned items with results from an earlier version of the resume or context.</summary>
    private sealed record PlanSummary(string Kind, int Items, int Requests, int Candidates, string Model, string Effort,
        double? LowUsd, double? HighUsd, string[] Sample, int Earlier, PlanOption? OnlyNew);

    private static IResult Plan(AiRunner runner, AiRequest req, Func<(AiSession, object), PlanSummary, IResult> then, bool alternatives = false)
    {
        AiSession s;
        try
        {
            s = runner.Open();
        }
        catch (AiSetupException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        var filter = new AiFilter(req.Site, req.Days, req.Keys, req.OnlyNew);
        // After the resume or context changes, offer to do only the jobs that have no results yet.
        var offer = alternatives && !req.Redo && !req.OnlyNew;
        switch (req.Kind)
        {
            case "titles":
            {
                var p = runner.PlanTitles(s, filter, req.Redo, req.Limit);
                var e = p.Estimate;
                var onlyNew = offer && p.Earlier > 0 ? runner.PlanTitles(s, filter with { OnlyNew = true }, false, req.Limit) : null;
                return then((s, p), new PlanSummary("titles", p.Titles.Count, e.Requests, p.Titles.Count, e.Model, e.Effort, e.LowUsd, e.HighUsd,
                    [.. p.Titles.Take(8)], p.Earlier, onlyNew is null ? null
                        : new PlanOption(onlyNew.Titles.Count, onlyNew.Estimate.Requests, onlyNew.Estimate.LowUsd, onlyNew.Estimate.HighUsd, [.. onlyNew.Titles.Take(8)])));
            }
            case "analyze":
            {
                var p = runner.PlanAnalysis(s, filter, req.Redo, req.Limit);
                var e = p.Estimate;
                var onlyNew = offer && p.Earlier > 0 ? runner.PlanAnalysis(s, filter with { OnlyNew = true }, false, req.Limit) : null;
                return then((s, p), new PlanSummary("analyze", p.Jobs.Count, e.Requests, p.Candidates, e.Model, e.Effort, e.LowUsd, e.HighUsd,
                    [.. p.Jobs.Take(8).Select(j => $"{j.Site}: {j.Title}")], p.Earlier, onlyNew is null ? null
                        : new PlanOption(onlyNew.Jobs.Count, onlyNew.Estimate.Requests, onlyNew.Estimate.LowUsd, onlyNew.Estimate.HighUsd,
                            [.. onlyNew.Jobs.Take(8).Select(j => $"{j.Site}: {j.Title}")])));
            }
            default:
                return Results.BadRequest(new { error = $"Unknown kind '{req.Kind}'." });
        }
    }

    private static object AutomationState(AutomationStore store, AutoScreener screener, JobNotifier notifier, object? saved = null)
    {
        var status = notifier.Status();
        return new
        {
            autoScreen = store.AutoScreen, screening = screener.Status(), maxSingle = JobNotifier.MaxSingle, saved,
            automations = store.All.Select(a => new { automation = a, status = status.GetValueOrDefault(a.Id) }),
        };
    }

    /// <summary>Runs a change to the automations and answers with the new state, or the reason it can't be saved.</summary>
    private static IResult Guarded(Func<object?> change, AutomationStore store, AutoScreener screener, JobNotifier notifier)
    {
        try
        {
            var saved = change();
            return Results.Ok(AutomationState(store, screener, notifier, saved));
        }
        catch (SettingsException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            return Results.Conflict(new { error = $"Couldn't save: {ex.Message}" });
        }
    }

    private static IResult Guarded(Action change, AutomationStore store, AutoScreener screener, JobNotifier notifier) =>
        Guarded(() => { change(); return null; }, store, screener, notifier);

    private static string SourceName(KeySource s) => s.ToString().ToLowerInvariant();

    private static object SettingsState(AnthropicCredentials keys, AiSettings ai)
    {
        var k = keys.Status();
        var c = ai.Current;
        var d = ai.Defaults;
        return new
        {
            apiKey = new
            {
                saved = k.Saved, last4 = k.SavedLast4, source = SourceName(k.Source), sourceText = k.SourceText,
                homeAssistantOption = k.HomeAssistantOptionSet, environment = k.EnvironmentSet, profile = k.ProfileFound,
            },
            ai = new { c.TitleModel, c.TitleEffort, c.Model, c.AnalysisEffort, c.AutoScreenDailyLimitUsd },
            defaults = new { d.TitleModel, d.TitleEffort, d.Model, d.AnalysisEffort, d.AutoScreenDailyLimitUsd },
            models = AiSettings.Models, efforts = AiSettings.Efforts, homeAssistant = File.Exists(keys.OptionsFile),
            hassNotify = Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN") is { Length: > 0 },
        };
    }

    private static IResult KeyGuard(Action change, AnthropicCredentials keys, AiSettings ai)
    {
        try
        {
            change();
            return Results.Ok(SettingsState(keys, ai));
        }
        catch (KeyException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return Results.Conflict(new { error = "Couldn't save the setting; the database is busy. Try again." });
        }
    }

    private static IResult Guard(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (ProfileException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Results.Conflict(new { error = $"Couldn't read or write the file: {ex.Message}" });
        }
    }

    /// <summary>The request body, or null when it's longer than <paramref name="max"/> bytes.</summary>
    private static async Task<byte[]?> ReadBody(HttpRequest request, long max, CancellationToken ct)
    {
        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > max) return null;
            body.Write(buffer, 0, read);
        }
        return body.ToArray();
    }

    private static string ContentType(string extension) => extension switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".md" => "text/markdown; charset=utf-8",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// The UI has no login, so it only serves this machine: the Host header must name localhost (defeats DNS rebinding),
    /// and changes must carry the page's own header and come from the same origin (defeats other sites posting to it).
    /// </summary>
    /// <summary>
    /// The Home Assistant app: Home Assistant's ingress proxy logs the user in and is the only client allowed (any other
    /// address is refused), and changes still need the page's own header and must come from the page.
    /// </summary>
    private static async Task IngressOnly(HttpContext ctx, Func<Task> next, System.Net.IPAddress proxy)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is not null && remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (remote is null || !remote.Equals(proxy))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsync("Open JobScraper from Home Assistant's sidebar.");
            return;
        }
        if (!await ChangesFromThePage(ctx)) return;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
        await next();
    }

    /// <summary>Changes must carry the page's own header and come from the same origin (other sites can't add the header).</summary>
    private static async Task<bool> ChangesFromThePage(HttpContext ctx)
    {
        if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) return true;
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        if (ctx.Request.Headers[CsrfHeader] == "1" && site is "" or "same-origin" or "none") return true;
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync("Changes are only accepted from the JobScraper page itself.");
        return false;
    }

    private static async Task LocalOnly(HttpContext ctx, Func<Task> next)
    {
        var host = ctx.Request.Host.Host;
        if (host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1"))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("This UI only answers requests for localhost.");
            return;
        }
        if (!await ChangesFromThePage(ctx)) return;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
        await next();
    }
}
