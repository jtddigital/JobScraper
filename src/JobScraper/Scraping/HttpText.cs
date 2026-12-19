using System.Text;

namespace JobScraper.Scraping;

/// <summary>
/// Reads an HTTP answer as text without trusting its character-set label: some sites send one .NET doesn't know (Adzuna's
/// API is one), and ReadAsStringAsync then fails outright. The bytes are decoded with the labelled character set when it's
/// a real one (common misspellings such as "utf8" included), with UTF-8 otherwise, and a byte order mark wins over both.
/// </summary>
public static class HttpText
{
    public static async Task<string> ReadAsync(HttpContent content, CancellationToken ct = default) =>
        Decode(await content.ReadAsByteArrayAsync(ct), content.Headers.ContentType?.CharSet);

    public static string Decode(byte[] bytes, string? charset)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        return (Lookup(charset) ?? Encoding.UTF8).GetString(bytes);
    }

    public static Encoding? Lookup(string? charset)
    {
        var cs = (charset ?? "").Trim().Trim('"', '\'').ToLowerInvariant();
        if (cs.Length == 0) return null;
        if (cs is "utf8" or "utf_8" or "utf-8" or "unicode-1-1-utf-8") return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(cs);
        }
        catch (ArgumentException)
        {
            return null; // not a character set .NET knows: UTF-8
        }
    }
}
