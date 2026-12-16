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

    /// <summary>
    /// An annual pay figure from salary text: the middle of a range ("100,000 - 150,000" → 125000, "$120K–$140K" → 130000),
    /// the amount itself when there's one, hourly pay × 2080 and monthly × 12. Null when there's no amount.
    /// </summary>
    public static int? SalaryEstimate(string? salary)
    {
        if (string.IsNullOrWhiteSpace(salary)) return null;
        var amounts = new List<double>();
        foreach (Match m in Money().Matches(salary))
        {
            var digits = m.Groups["n"].Value;
            // 100,000 / 100.000 / 100 000 are thousands; 85.5 is a decimal.
            var thousands = ThousandsGroups().IsMatch(digits);
            var number = CommasAndCents().IsMatch(digits) ? digits.Replace(",", "") // 188,054.85
                : thousands ? digits.Replace(",", "").Replace(".", "").Replace(" ", "").Replace("\u00a0", "")
                : digits.Replace(",", ".");
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
            if (m.Groups["k"].Success) v *= 1000;
            if (m.Groups["m"].Success) v *= 1_000_000;
            amounts.Add(v);
        }
        if (amounts.Count == 0) return null;
        var lower = salary.ToLowerInvariant();
        var multiplier = HourlyWords().IsMatch(lower) ? 2080 : MonthlyWords().IsMatch(lower) ? 12 : 1;
        var values = amounts.Select(a => a * multiplier).Where(a => a >= 1000).ToList(); // drops stray small numbers (e.g. "401k", "2 roles")
        if (values.Count == 0) return null;
        var mid = values.Count >= 2 ? (values[0] + values[1]) / 2 : values[0];
        return (int)Math.Round(mid);
    }

    [GeneratedRegex(@"(?<n>\d{1,3}(?:[,. \u00a0]\d{3})+(?:\.\d+)?|\d+(?:[.,]\d+)?)\s*(?:(?<k>[kK])\b|(?<m>[mM])(?:illion)?\b)?")]
    private static partial Regex Money();

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+\.\d{1,2}$")]
    private static partial Regex CommasAndCents();

    [GeneratedRegex(@"^\d{1,3}(?:[,. \u00a0]\d{3})+$")]
    private static partial Regex ThousandsGroups();

    [GeneratedRegex(@"\b(per hour|an hour|/\s*h(ou)?r|hourly|/hr)\b|/hr")]
    private static partial Regex HourlyWords();

    [GeneratedRegex(@"\b(per month|a month|monthly|/\s*mo(nth)?)\b")]
    private static partial Regex MonthlyWords();

    [GeneratedRegex(@"^\d(\.\d+)?E\+\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex ExcelMangledNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
