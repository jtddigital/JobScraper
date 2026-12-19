using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JobScraper.Automation;

namespace JobScraper.HomeAssistant;

/// <summary>
/// Home Assistant Core's REST API, through the Supervisor's proxy (<c>http://supervisor/core/api</c>, authorized with the
/// <c>SUPERVISOR_TOKEN</c> the Supervisor gives the app when <c>homeassistant_api: true</c>). Only available inside the
/// Home Assistant app.
/// </summary>
public sealed class HassApi(IHttpClientFactory httpFactory, IConfiguration config, ILogger<HassApi> logger)
{
    public const string HttpClientName = "hass";

    private string? Token => Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN") is { Length: > 0 } t ? t : null;

    private string CoreApi => (config["HomeAssistant:CoreApi"] is { Length: > 0 } u ? u : "http://supervisor/core/api").TrimEnd('/');

    /// <summary>Running as the Home Assistant app, with access to Home Assistant's API.</summary>
    public bool Available => Token is not null;

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var r = new HttpRequestMessage(method, $"{CoreApi}/{path.TrimStart('/')}");
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (body is not null) r.Content = JsonContent.Create(body, body.GetType());
        return r;
    }

    public sealed record NotifyAction(string Id, string Name);

    /// <summary>The notify actions Home Assistant offers (notify.mobile_app_…, notify.persistent_notification, …).</summary>
    public async Task<IReadOnlyList<NotifyAction>> NotifyActionsAsync(CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("This only works in the Home Assistant app.");
        using var request = Request(HttpMethod.Get, "services");
        using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await JobScraper.Scraping.HttpText.ReadAsync(response.Content, ct));
        var list = new List<NotifyAction>();
        foreach (var domain in doc.RootElement.EnumerateArray())
        {
            if (domain.GetProperty("domain").GetString() != "notify" || !domain.TryGetProperty("services", out var services)) continue;
            foreach (var s in services.EnumerateObject())
            {
                if (s.Name is "send_message") continue; // the entity-based action needs a target; the classic ones don't
                var name = s.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } nn ? nn : s.Name;
                list.Add(new NotifyAction($"notify.{s.Name}", name));
            }
        }
        return [.. list.OrderBy(a => a.Id.StartsWith("notify.mobile_app_", StringComparison.Ordinal) ? 0 : 1).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Calls a notify action. Returns an error message, or null when Home Assistant accepted it.</summary>
    public async Task<string?> NotifyAsync(string action, string title, string message, string url, CancellationToken ct)
    {
        if (!Available) return "Home Assistant (this instance) only works in the Home Assistant app.";
        var service = action.StartsWith("notify.", StringComparison.Ordinal) ? action["notify.".Length..] : action;
        object body = url.Length > 0
            ? new { title, message, data = new { url, clickAction = url } } // url: iOS companion app; clickAction: Android
            : new { title, message };
        try
        {
            using var request = Request(HttpMethod.Post, $"services/notify/{Uri.EscapeDataString(service)}", body);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return null;
            var text = (await JobScraper.Scraping.HttpText.ReadAsync(response.Content, ct)).ReplaceLineEndings(" ").Trim();
            return $"Home Assistant answered {(int)response.StatusCode} {response.ReasonPhrase}." + (text.Length > 0 ? $" {text[..Math.Min(200, text.Length)]}" : "");
        }
        catch (HttpRequestException ex)
        {
            return $"Couldn't reach Home Assistant: {ex.Message}";
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return "Home Assistant didn't answer within 15 seconds.";
        }
    }

    /// <summary>Sets a state (a sensor JobScraper publishes). Failures are logged once in a while, never thrown.</summary>
    public async Task SetStateAsync(string entityId, string state, object attributes, CancellationToken ct)
    {
        if (!Available) return;
        try
        {
            using var request = Request(HttpMethod.Post, $"states/{entityId}", new { state, attributes });
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) logger.LogDebug("Setting {Entity} failed: {Status}", entityId, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug("Setting {Entity} failed: {Error}", entityId, ex.Message);
        }
    }
}

/// <summary>The seventh notification service, "Home Assistant (this instance)": calls a notify action directly.</summary>
public sealed class HassNotificationSender(HassApi hass) : INotificationSender
{
    public bool Handles(string service) => service == "hass";

    public async Task<(bool Ok, string? Error)> SendAsync(JobAutomation a, JobNotifier.NotifyMessage m, CancellationToken ct)
    {
        var error = await hass.NotifyAsync(a.NotifyAction, m.Automation, m.Body, m.Url, ct);
        return (error is null, error);
    }
}
