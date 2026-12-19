namespace JobScraper.Scraping;

/// <summary>
/// Recognizes a bot check (Cloudflare's "Just a moment..." challenge) instead of the site's own answer. JobScraper doesn't
/// try to get past one: the site has decided it's a bot, so its platform is left alone for a while (<see cref="HostGroups"/>).
/// </summary>
public static class BotCheck
{
    public static async Task<bool> IsBotCheckAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if ((int)resp.StatusCode is not (429 or 403 or 503)) return false;
        if (resp.Headers.TryGetValues("cf-mitigated", out var m) && m.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase))) return true;
        if (resp.Content.Headers.ContentType?.MediaType is not "text/html") return false;
        await resp.Content.LoadIntoBufferAsync(ct);
        var text = await HttpText.ReadAsync(resp.Content, ct);
        return text.Contains("_cf_chl_opt", StringComparison.Ordinal) || text.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase);
    }
}
