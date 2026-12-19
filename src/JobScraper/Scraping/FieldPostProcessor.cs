using System.Globalization;
using System.Text.RegularExpressions;
using JobScraper.Templates;

namespace JobScraper.Scraping;

/// <summary>Applies a field's regex / transform / format to a raw extracted value.</summary>
public static class FieldPostProcessor
{
    public static string? Apply(FieldSpec spec, string? value, Uri pageUri)
    {
        if (spec.Const is not null) value = spec.Const;
        value = Normalize(value);
        if (value is null) return null;

        if (spec.Regex is not null)
        {
            var m = Regex.Match(value, spec.Regex, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (!m.Success) return null;
            value = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
        }

        value = spec.Transform?.ToLowerInvariant() switch
        {
            null or "" => value,
            "epochms" => long.TryParse(value, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value,
            "epochs" => long.TryParse(value, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value,
            "date" => ParseDate(value) is { } d ? d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value,
            "absoluteurl" => Absolute(value, pageUri),
            "lower" => value.ToLowerInvariant(),
            "text" => Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]+>", "")), @"\s+", " ").Trim(), // HTML to plain text
            "upper" => value.ToUpperInvariant(),
            var t => throw new InvalidOperationException($"Unknown transform '{t}'."),
        };

        if (spec.Format is not null) value = spec.Format.Replace("{0}", value);
        return Normalize(value);
    }

    /// <summary>A date in ISO or another common form, including RSS's "Mon, 07 Dec 2026 11:30:20 -0500" (and "GMT"/"EST").</summary>
    public static DateTimeOffset? ParseDate(string value)
    {
        var v = value.Trim();
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return d;
        // RFC 822 offsets without a colon, and US zone names.
        v = Regex.Replace(v, @"(\s|\d)([+-])(\d{2})(\d{2})$", "$1$2$3:$4"); // "-0500" (RSS) or "T18:38:00+0000" (ISO without the colon)
        v = Regex.Replace(v, @"\s(EST|EDT|CST|CDT|MST|MDT|PST|PDT)$", m => " " + m.Groups[1].Value switch
        {
            "EST" => "-05:00", "EDT" => "-04:00", "CST" => "-06:00", "CDT" => "-05:00", "MST" => "-07:00", "MDT" => "-06:00", "PST" => "-08:00", _ => "-07:00",
        });
        return DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out d) ? d : null;
    }

    public static string Absolute(string url, Uri baseUri) =>
        Uri.TryCreate(baseUri, url, out var abs) ? abs.ToString() : url;

    private static string? Normalize(string? s)
    {
        if (s is null) return null;
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s;
    }
}
