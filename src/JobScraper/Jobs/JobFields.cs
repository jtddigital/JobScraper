using System.Globalization;
using System.Text.RegularExpressions;

namespace JobScraper.Jobs;

/// <summary>How a job's identity and derived columns are worked out (the same for scraped jobs and imported CSV rows).</summary>
public static partial class JobFields
{
    /// <summary>
    /// Identity for AI results, stars and notifications: the posting URL survives an Excel round trip better than a numeric id.
    /// (The same as <see cref="Matching.AiJob.Key"/>.)
    /// </summary>
    public static string JobKey(string site, string? jobId, string title, string? url) =>
        $"{site}|{(string.IsNullOrWhiteSpace(url) ? $"{jobId}|{title}" : url.Trim())}".ToLowerInvariant();

    public static string? UrlKey(string site, string? url) =>
        string.IsNullOrWhiteSpace(url) ? null : $"{site}|url:{url.Trim()}".ToLowerInvariant();

    /// <summary>
    /// The id can't be trusted on its own: it's missing, or Excel turned it into scientific notation (e.g. "1.04629E+11"
    /// after an edit-and-save). Such jobs are also known by their URL.
    /// </summary>
    public static bool WeakId(string? id) => string.IsNullOrWhiteSpace(id) || ExcelMangledNumber().IsMatch(id);

    /// <summary>A ShortList value counts when it holds anything other than blank, n, no, 0, false or -.</summary>
    public static bool IsShortListed(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() is not ("" or "n" or "no" or "0" or "false" or "-");

    /// <summary>Titles are matched case- and whitespace-insensitively, so identical titles across companies are screened once.</summary>
    public static string NormalizeTitle(string title) => Spaces().Replace(title.Trim().ToLowerInvariant(), " ");

    /// <summary>"12" → (12, false); "30+" → (30, true); anything else → (null, false).</summary>
    public static (int? Days, bool AtLeast) ParseDays(string? daysSincePosted)
    {
        var s = (daysSincePosted ?? "").Trim();
        var atLeast = s.EndsWith('+');
        return int.TryParse(s.TrimEnd('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? (d, atLeast) : (null, false);
    }

    [GeneratedRegex(@"^\d(\.\d+)?E\+\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex ExcelMangledNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
