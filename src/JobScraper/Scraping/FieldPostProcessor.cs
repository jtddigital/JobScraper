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
            "date" => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value,
            "absoluteurl" => Absolute(value, pageUri),
            "lower" => value.ToLowerInvariant(),
            "upper" => value.ToUpperInvariant(),
            var t => throw new InvalidOperationException($"Unknown transform '{t}'."),
        };

        if (spec.Format is not null) value = spec.Format.Replace("{0}", value);
        return Normalize(value);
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
