using System.Text;

namespace JobScraper.Jobs;

/// <summary>
/// CSV for the one-time import of the old jobs.csv (a table addressed by column name, so hand-reordered or added columns
/// work) and for the export's cells (<see cref="FormatRow"/>, <see cref="Escape"/>). Reads UTF-8 with or without a BOM, and
/// falls back to Windows-1252 for a file Excel saved as plain "CSV (Comma delimited)".
/// </summary>
public sealed class CsvTable
{
    static CsvTable() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public List<string> Columns { get; }
    public List<string[]> Rows { get; } = [];

    public CsvTable(IEnumerable<string> columns) => Columns = columns.ToList();

    public int IndexOf(string column) =>
        Columns.FindIndex(c => string.Equals(c.Trim(), column, StringComparison.OrdinalIgnoreCase));

    public string Get(string[] row, string column)
    {
        var i = IndexOf(column);
        return i >= 0 && i < row.Length ? row[i] : "";
    }

    /// <summary>Adds any of <paramref name="columns"/> the table lacks, at the end. Returns true if the table changed.</summary>
    public bool EnsureColumns(IEnumerable<string> columns)
    {
        var missing = columns.Where(c => IndexOf(c) < 0).ToList();
        if (missing.Count == 0) return false;
        Columns.AddRange(missing);
        for (var r = 0; r < Rows.Count; r++)
        {
            var row = Rows[r];
            Array.Resize(ref row, Columns.Count);
            for (var i = 0; i < row.Length; i++) row[i] ??= "";
            Rows[r] = row;
        }
        return true;
    }

    /// <summary>Reads the whole file. Opens it so that reading works even while Excel (or another writer) has it open.</summary>
    public static CsvTable Read(string path)
    {
        using var stream = OpenShared(path);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Parse(Decode(memory.ToArray()));
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static CsvTable Parse(string text)
    {
        var rows = ParseRows(text).ToList();
        var table = new CsvTable(rows.Count > 0 ? rows[0] : []);
        foreach (var raw in rows.Skip(1))
        {
            if (raw.Length == 1 && raw[0].Length == 0) continue; // blank line
            if (raw.Length > table.Columns.Count)
                for (var i = table.Columns.Count; i < raw.Length; i++) table.EnsureColumns([$"Column{i + 1}"]);
            var row = new string[table.Columns.Count];
            for (var i = 0; i < row.Length; i++) row[i] = i < raw.Length ? Unprotect(raw[i]) : "";
            table.Rows.Add(row);
        }
        return table;
    }

    public static string FormatRow(IEnumerable<string?> cells) => string.Join(',', cells.Select(Escape));

    public static string Escape(string? value)
    {
        value ??= "";
        value = value.ReplaceLineEndings(" ");
        // Text from career sites can start with = + - @ (e.g. "=MSL/Senior MSL ..." or "- 24-month Secondment ...").
        // Spreadsheets read such a cell as a formula: Excel shows #NAME? and saves that, and a hostile title could run a
        // formula on the user's machine. A leading apostrophe keeps it plain text (OWASP's CSV-injection advice).
        if (LooksLikeFormula(value)) value = "'" + value;
        return value.IndexOfAny([',', '"']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }

    // Undoes Escape's apostrophe on read ("'=MSL ..." -> "=MSL ..."); writing adds it back.
    private static string Unprotect(string v) => v.Length > 1 && v[0] == '\'' && LooksLikeFormula(v[1..]) ? v[1..] : v;

    // = and @ always start a formula; + and - do unless the cell is just a sign or a plain number ("-", "-5"), which Excel keeps intact.
    private static bool LooksLikeFormula(string v) =>
        v.Length > 0 && (v[0] is '=' or '@' or '\t'
                         || (v[0] is '+' or '-' && v.Length > 1 && !double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)));

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252).GetString(bytes); // Excel's "CSV (Comma delimited)" on Western Windows
        }
    }

    /// <summary>Minimal RFC 4180 reader (quoted fields, escaped quotes, CRLF or LF).</summary>
    private static IEnumerable<string[]> ParseRows(string text)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') inQuotes = false;
                else field.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == ',') { fields.Add(field.ToString()); field.Clear(); }
            else if (ch == '\n')
            {
                fields.Add(field.ToString().TrimEnd('\r')); field.Clear();
                yield return fields.ToArray(); fields.Clear();
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || fields.Count > 0) { fields.Add(field.ToString().TrimEnd('\r')); yield return fields.ToArray(); }
    }
}
