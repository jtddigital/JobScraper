using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace JobScraper.Scraping;

/// <summary>
/// Some career sites (Workday among them) sit behind Cloudflare, which can answer .NET's own HTTP client with a bot check
/// (HTTP 429 or 403 and a "Just a moment..." page) based on how its TLS connection looks, while a browser or curl on the same
/// machine is let through. When that happens and curl is installed, the request is sent again with curl, and later requests
/// to the same platform go straight to curl.
/// </summary>
public sealed class BotCheckFallbackHandler(ILogger<BotCheckFallbackHandler> logger) : DelegatingHandler
{
    private static readonly ConcurrentDictionary<string, DateTime> UseCurlUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<string?> Curl = new(FindCurl);

    /// <summary>The curl program to use, or null for none. Tests set it.</summary>
    public static Func<string?> CurlPath { get; set; } = () => Curl.Value;

    /// <summary>How long a platform keeps going through curl after its bot check stopped .NET's client.</summary>
    public static TimeSpan Remember { get; set; } = TimeSpan.FromHours(6);

    public static void Reset() => UseCurlUntil.Clear();

    /// <summary>Set on a bot check answer that curl was also refused for.</summary>
    public const string CurlTriedHeader = "X-JobScraper-Curl-Tried";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var host = request.RequestUri?.Host;
        var curl = CurlPath();
        if (host is null || curl is null || request.RequestUri!.Scheme != Uri.UriSchemeHttps) return await base.SendAsync(request, ct);

        // Read the body first: the request may have to be sent twice.
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        var group = HostGroups.Key(host);
        if (UseCurlUntil.TryGetValue(group, out var until) && until > DateTime.UtcNow)
        {
            var direct = await CurlAsync(curl, request, body, ct);
            RunLog.Write($"(sent with curl: {group}'s bot check refused the built-in client earlier) → {(int)direct.StatusCode}");
            return direct;
        }

        var resp = await base.SendAsync(request, ct);
        if (!await IsBotCheckAsync(resp, ct)) return resp;

        logger.LogInformation("{Host}: Cloudflare's bot check answered HTTP {Status}; trying again with curl", host, (int)resp.StatusCode);
        RunLog.Write($"{request.Method} {RunLog.Short(request.RequestUri)} → {(int)resp.StatusCode}: Cloudflare's bot check; trying again with curl");
        var viaCurl = await CurlAsync(curl, request, body, ct);
        RunLog.Write($"curl → {(int)viaCurl.StatusCode}{(viaCurl.IsSuccessStatusCode ? $"; {group} goes through curl for the next {Remember.TotalHours:0} hours" : "")}");
        if (viaCurl.IsSuccessStatusCode)
        {
            logger.LogInformation("{Host}: curl got through; requests to {Group} use curl for the next {Hours} hours", host, group, Remember.TotalHours);
            UseCurlUntil[group] = DateTime.UtcNow + Remember;
            resp.Dispose();
            return viaCurl;
        }
        viaCurl.Dispose();
        resp.Headers.TryAddWithoutValidation(CurlTriedHeader, "1");
        return resp;
    }

    /// <summary>True for Cloudflare's challenge page rather than the site's own answer.</summary>
    public static async Task<bool> IsBotCheckAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if ((int)resp.StatusCode is not (429 or 403 or 503)) return false;
        if (resp.Headers.TryGetValues("cf-mitigated", out var m) && m.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase))) return true;
        if (resp.Content.Headers.ContentType?.MediaType is not "text/html") return false;
        await resp.Content.LoadIntoBufferAsync(ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return text.Contains("_cf_chl_opt", StringComparison.Ordinal) || text.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> CurlAsync(string curl, HttpRequestMessage request, byte[]? body, CancellationToken ct)
    {
        var bodyFile = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo(curl)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = body is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in CurlArguments(request, body is not null, bodyFile)) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi) ?? throw new HttpRequestException("could not start curl");
            if (body is not null)
            {
                await p.StandardInput.BaseStream.WriteAsync(body, ct);
                p.StandardInput.Close();
            }
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                throw;
            }
            if (p.ExitCode != 0) throw new HttpRequestException($"curl failed ({p.ExitCode}): {(await stderr).Trim()}");

            // -w writes "status content-type" after the transfer.
            var info = (await stdout).Trim().Split(' ', 2);
            var status = int.TryParse(info[0], out var s) ? s : 0;
            var resp = new HttpResponseMessage((HttpStatusCode)status)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(await File.ReadAllBytesAsync(bodyFile, ct)),
            };
            if (info.Length > 1 && MediaTypeHeaderValue.TryParse(info[1], out var type)) resp.Content.Headers.ContentType = type;
            return resp;
        }
        finally
        {
            try { File.Delete(bodyFile); } catch (IOException) { }
        }
    }

    /// <summary>The curl command line for a request (headers include the client's defaults, such as User-Agent).</summary>
    public static List<string> CurlArguments(HttpRequestMessage request, bool hasBody, string outputFile)
    {
        var args = new List<string> { "--silent", "--show-error", "--compressed", "--location", "--max-time", "60",
                                      "--request", request.Method.Method, "--output", outputFile,
                                      "--write-out", "%{http_code} %{content_type}" };
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers = request.Headers;
        if (request.Content is not null) headers = headers.Concat(request.Content.Headers);
        foreach (var (name, values) in headers)
        {
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || name.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
            // Accept-Encoding is curl's to choose, given --compressed.
            if (name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            var separator = name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ? " " : ", ";
            args.Add("--header");
            args.Add($"{name}: {string.Join(separator, values)}");
        }
        if (hasBody)
        {
            args.Add("--data-binary");
            args.Add("@-");
        }
        args.Add(request.RequestUri!.AbsoluteUri);
        return args;
    }

    private static string? FindCurl()
    {
        var name = OperatingSystem.IsWindows() ? "curl.exe" : "curl";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
