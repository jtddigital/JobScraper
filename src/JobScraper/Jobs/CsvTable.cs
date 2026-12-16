using System.Text;

namespace JobScraper.Jobs;

/// <summary>
/// The jobs CSV as a table addressed by column name, so a person can reorder columns or add their own (e.g. in Excel)
/// without breaking the scraper. Reads UTF-8 with or without a BOM, and falls back to Windows-1252 for a file Excel saved
/// as plain "CSV (Comma delimited)". Always writes UTF-8 with a BOM, atomically (temp file + rename).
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

    public void Set(string[] row, string column, string? value)
    {
        var i = IndexOf(column);
        if (i < 0) throw new ArgumentException($"No column '{column}'.", nameof(column));
        row[i] = value ?? "";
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

    /// <summary>A new row (all cells empty) with the given values, laid out in this table's column order.</summary>
    public string[] NewRow(IReadOnlyDictionary<string, string?> values)
    {
        var row = new string[Columns.Count];
        for (var i = 0; i < row.Length; i++)
            row[i] = values.TryGetValue(Columns[i].Trim(), out var v) ? v ?? "" : "";
        return row;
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

    /// <summary>Only the header row (cheap; used before each append so rows follow the file's current column order).</summary>
    public static List<string> ReadHeader(string path)
    {
        using var reader = new StreamReader(OpenShared(path), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var line = reader.ReadLine() ?? "";
        return ParseRows(line).FirstOrDefault()?.ToList() ?? [];
    }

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

    public string Serialize()
    {
        var sb = new StringBuilder();
        sb.AppendLine(FormatRow(Columns));
        foreach (var row in Rows) sb.AppendLine(FormatRow(row));
        return sb.ToString();
    }

    /// <summary>Writes the whole table: to a temp file first, then renamed over the target (retried while e.g. Excel holds it).</summary>
    public void WriteAtomically(string path)
    {
        var temp = path + ".writing";
        File.WriteAllText(temp, Serialize(), new UTF8Encoding(true));
        try
        {
            Retry(() => File.Move(temp, path, overwrite: true));
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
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

    /// <summary>Retries briefly on IOException (file open in Excel or being written by the other process).</summary>
    public static void Retry(Action action, int attempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < attempts)
            {
                Thread.Sleep(1000 * attempt);
            }
        }
    }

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

/// <summary>
/// Cross-process write lock for the jobs CSV: a "jobs.csv.lock" file held open exclusively. The scraper service takes it to
/// append rows and the AI commands take it to merge their results, so neither overwrites the other's changes.
/// (Excel is not part of this; it locks the CSV itself, which makes writes retry and then fail with a clear message.)
/// </summary>
public static class CsvLock
{
    public static IDisposable Acquire(string csvPath, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            try
            {
                return new FileStream(csvPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(200);
            }
        }
    }
}
