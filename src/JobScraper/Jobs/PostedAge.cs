using System.Globalization;
using System.Text.RegularExpressions;

namespace JobScraper.Jobs;

/// <summary>
/// Turns whatever a site reports as a job's posting date into whole days since posting, as of a given moment.
/// Understands ISO dates and timestamps, "Dec 15, 2026", "15.12.2026", Unix epochs, Java-style dates
/// ("Tue Dec 15 02:00:00 UTC 2026"), and relative text such as "Posted Today", "Posted Yesterday", "Posted 3 Days Ago",
/// "2 weeks ago" and Workday's "Posted 30+ Days Ago" (which only gives a lower bound, so it becomes "30+").
/// </summary>
public static partial class PostedAge
{
    [GeneratedRegex(@"\b(today|just posted|just now|posted now)\b")]
    private static partial Regex TodayPattern();

    [GeneratedRegex(@"(?<over>over |more than )?(?<n>\d+|an?|one)\s*(?<plus>\+)?\s*(?<unit>second|sec|minute|min|hour|hr|day|week|month|year)s?\s+ago")]
    private static partial Regex RelativePattern();

    [GeneratedRegex(@"^(date\s*)?(posted|published|opened|created)(\s*(on|date))?\s*:?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex LabelPrefix();

    [GeneratedRegex(@"^[A-Za-z]{3} (?<mon>[A-Za-z]{3}) (?<day>\d{1,2}) [\d:]+ [A-Za-z]+ (?<year>\d{4})$")]
    private static partial Regex JavaDate();

    private static readonly CultureInfo[] Cultures = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("en-GB")];

    /// <summary>"12", "30+" (the site only says "30+ days"), or null when the value is missing or not understood.</summary>
    public static string? DaysSince(string? posted, DateTimeOffset asOf)
    {
        if (!TryParse(posted, asOf, out var date, out var orEarlier)) return null;
        var days = Math.Max(0, DateOnly.FromDateTime(asOf.UtcDateTime).DayNumber - date.DayNumber);
        return orEarlier ? $"{days}+" : days.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The posting date, and whether the site only told us "on or before" that date.</summary>
    public static bool TryParse(string? posted, DateTimeOffset asOf, out DateOnly date, out bool orEarlier)
    {
        date = default;
        orEarlier = false;
        if (string.IsNullOrWhiteSpace(posted)) return false;

        var today = DateOnly.FromDateTime(asOf.UtcDateTime);
        var s = posted.Trim();
        var lower = s.ToLowerInvariant();

        if (TodayPattern().IsMatch(lower)) { date = today; return true; }
        if (lower.Contains("yesterday")) { date = today.AddDays(-1); return true; }

        var rel = RelativePattern().Match(lower);
        if (rel.Success)
        {
            var nText = rel.Groups["n"].Value;
            var n = nText is "a" or "an" or "one" ? 1 : int.Parse(nText, CultureInfo.InvariantCulture);
            var days = rel.Groups["unit"].Value switch
            {
                "day" => n,
                "week" => n * 7,
                "month" => n * 30,
                "year" => n * 365,
                _ => 0, // seconds, minutes, hours
            };
            date = today.AddDays(-days);
            orEarlier = rel.Groups["plus"].Success || rel.Groups["over"].Success;
            return true;
        }

        if (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            DateTimeOffset? epoch = s.Length switch
            {
                13 => DateTimeOffset.FromUnixTimeMilliseconds(number),
                10 => DateTimeOffset.FromUnixTimeSeconds(number),
                _ => null,
            };
            if (epoch is { } e) return Accept(DateOnly.FromDateTime(e.UtcDateTime), today, out date);
            if (s.Length == 8 && DateOnly.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var compact))
                return Accept(compact, today, out date);
            return false;
        }

        s = LabelPrefix().Replace(s, "").Trim();

        var java = JavaDate().Match(s);
        if (java.Success && DateOnly.TryParseExact($"{java.Groups["mon"].Value} {java.Groups["day"].Value} {java.Groups["year"].Value}",
                "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var javaDate))
            return Accept(javaDate, today, out date);

        if (DateOnly.TryParseExact(s, ["dd.MM.yyyy", "d.M.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dotted))
            return Accept(dotted, today, out date);

        foreach (var culture in Cultures)
        {
            if (DateTimeOffset.TryParse(s, culture, DateTimeStyles.AssumeUniversal, out var dto))
                return Accept(DateOnly.FromDateTime(dto.UtcDateTime), today, out date);
        }
        return false;
    }

    // Reject values that cannot be posting dates (e.g. a mis-mapped field holding a closing date years ahead).
    private static bool Accept(DateOnly candidate, DateOnly today, out DateOnly date)
    {
        date = candidate;
        return candidate.Year >= 2000 && candidate <= today.AddDays(2);
    }
}
