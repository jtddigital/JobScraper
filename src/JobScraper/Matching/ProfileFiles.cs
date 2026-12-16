using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace JobScraper.Matching;

/// <summary>One saved version of the resume or context file: a copy under Ai:HistoryPath with this record beside it.</summary>
public sealed record ProfileVersion(string Id, string FileName, DateTime SavedUtc, long Size, string Sha256, string Source, string? RestoredFrom = null)
{
    [JsonIgnore] public string Extension => Path.GetExtension(FileName).ToLowerInvariant();
}

/// <summary>A version as the UI lists it. <c>Source</c>: existing, outside, upload, edit or restore.</summary>
public sealed record ProfileVersionView(string Id, string FileName, DateTime SavedUtc, long Size, string Source, string? RestoredFrom,
    bool Current, bool HasText);

/// <summary>The resume or the context as the UI shows it. <c>Text</c> is the context's text, for the editor.</summary>
public sealed record ProfileFileState(string Kind, bool Enabled, string? FileName, string? CurrentId, string? Sha,
    IReadOnlyList<ProfileVersionView> Versions, string? Text, string? Note);

public sealed record ProfileSaveResult(ProfileFileState State, bool Changed, string Message);

/// <summary>A file can't be saved (wrong type, too big, open in another program ...); the message says why.</summary>
public sealed class ProfileException(string message) : Exception(message);

/// <summary>
/// The resume and context files the AI features read, with a version history. Before anything replaces one of them, the
/// file being replaced is copied into the history; a file changed outside JobScraper is copied in the next time it's looked
/// at (or an AI run starts). So every version is kept, and any of them can be restored.
/// </summary>
public sealed partial class ProfileFiles
{
    public const string Resume = "resume", Context = "context";
    public const long MaxResumeBytes = 10 * 1024 * 1024;
    public const int MaxContextChars = 100_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _resume;
    private readonly string? _context;
    private readonly string _history;
    private readonly Lock _lock = new();

    public ProfileFiles(IOptions<AiOptions> options, IHostEnvironment env)
    {
        var o = options.Value;
        string Full(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(env.ContentRootPath, p));
        _resume = Full(o.ResumePath);
        _context = string.IsNullOrWhiteSpace(o.ContextPath) ? null : Full(o.ContextPath);
        _history = Full(o.HistoryPath);
    }

    public static bool IsKind(string kind) => kind is Resume or Context;

    public ProfileFileState State(string kind)
    {
        lock (_lock) return StateLocked(kind);
    }

    /// <summary>Copies the files in use into the history if it doesn't have them yet.</summary>
    public void CaptureAll()
    {
        lock (_lock)
        {
            CaptureCurrent(Resume);
            if (_context is not null) CaptureCurrent(Context);
        }
    }

    public ProfileSaveResult SaveResume(string fileName, byte[] bytes)
    {
        var name = CleanFileName(fileName);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (!CandidateProfile.FileExtensions.Contains(ext))
            throw new ProfileException("Upload a PDF, a Word document (.docx), or a Markdown or text file (.md, .txt).");
        if (bytes.Length == 0) throw new ProfileException("That file is empty.");
        if (bytes.LongLength > MaxResumeBytes)
            throw new ProfileException($"That file is {bytes.LongLength / 1048576.0:0.#} MB; the limit is {MaxResumeBytes / 1048576} MB.");
        CheckContent(ext, bytes);

        lock (_lock)
        {
            if (CaptureCurrent(Resume)?.Sha == Sha(bytes))
                return new ProfileSaveResult(StateLocked(Resume), false, "That file is the same as your current resume, so nothing changed.");
            Replace(Resume, ext, bytes, name, "upload", null);
            return new ProfileSaveResult(StateLocked(Resume), true, $"Saved {name} as your resume.");
        }
    }

    /// <summary>Saves the context text. Empty text removes the context file (it stays in the history).</summary>
    public ProfileSaveResult SaveContext(string text, string? baseSha)
    {
        var configured = _context ?? throw new ProfileException(ContextOff);
        text = text.Replace("\r\n", "\n");
        if (text.Length > MaxContextChars)
            throw new ProfileException($"That's {text.Length:N0} characters; the limit is {MaxContextChars:N0}. It goes into every AI request, so shorter is cheaper.");

        lock (_lock)
        {
            var current = CaptureCurrent(Context);
            var changedOutside = baseSha is { Length: > 0 } && current?.Sha != baseSha;
            if (text.Trim().Length == 0)
            {
                if (current is null) return new ProfileSaveResult(StateLocked(Context), false, "There is no context file and the text is empty, so there's nothing to save.");
                foreach (var path in Candidates(configured).Where(File.Exists))
                {
                    Keep(Context, path);
                    Delete(path, null);
                }
                return new ProfileSaveResult(StateLocked(Context), true, "Context file removed: the AI now uses only your resume. Its last version is in the history.");
            }

            var bytes = new UTF8Encoding(false).GetBytes(text);
            if (current?.Sha == Sha(bytes)) return new ProfileSaveResult(StateLocked(Context), false, "No changes to save.");
            var fixedExt = Path.GetExtension(configured).ToLowerInvariant();
            var currentExt = current is { } c ? Path.GetExtension(c.Path).ToLowerInvariant() : "";
            var ext = fixedExt is ".md" or ".txt" ? fixedExt : currentExt is ".md" or ".txt" ? currentExt : ".md";
            Replace(Context, ext, bytes, Path.GetFileName(Target(configured, ext)), "edit", null);
            return new ProfileSaveResult(StateLocked(Context), true, changedOutside
                ? "Saved. The file had also been changed outside JobScraper since you opened it; that version is in the history."
                : "Saved.");
        }
    }

    public ProfileSaveResult Restore(string kind, string id)
    {
        if (Configured(kind) is null) throw new ProfileException(ContextOff);
        lock (_lock)
        {
            var current = CaptureCurrent(kind);
            var v = ReadVersions(kind).FirstOrDefault(x => x.Id == id) ?? throw new ProfileException("That version isn't in the history any more.");
            if (current?.Sha == v.Sha256) return new ProfileSaveResult(StateLocked(kind), false, "That version is already the current one.");
            var bytes = File.ReadAllBytes(StoredPath(kind, v));
            if (Sha(bytes) != v.Sha256) throw new ProfileException("The saved copy of that version is damaged, so it wasn't restored.");
            Replace(kind, v.Extension, bytes, v.FileName, "restore", v.Id);
            return new ProfileSaveResult(StateLocked(kind), true, "Restored: that version is the current one again.");
        }
    }

    /// <summary>A version and the path of its saved copy, or null when there's no such version.</summary>
    public (ProfileVersion Version, string Path)? Find(string kind, string id)
    {
        if (!IsKind(kind) || !IdPattern().IsMatch(id)) return null;
        lock (_lock)
        {
            var v = ReadVersions(kind).FirstOrDefault(x => x.Id == id);
            return v is null ? null : (v, StoredPath(kind, v));
        }
    }

    /// <summary>What Claude reads from a version: the text of a Word, Markdown or text file; null for a PDF (sent as is).</summary>
    public static string? TextOf(ProfileVersion v, string path) => v.Extension switch
    {
        ".pdf" => null,
        ".docx" => ProfileDocument.DocxText(File.ReadAllBytes(path)),
        _ => ProfileDocument.DecodeText(File.ReadAllBytes(path)),
    };

    /// <summary>
    /// The outline in context.example.md (next to the context file), to start a context from: its title and sections,
    /// without the setup instructions under the title.
    /// </summary>
    public string? ContextExample()
    {
        var path = Path.Combine(Path.GetDirectoryName(_context ?? _resume)!, "context.example.md");
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "ai", "context.example.md"); // shipped with the app
        if (!File.Exists(path)) return null;
        var lines = ProfileDocument.DecodeText(File.ReadAllBytes(path)).Replace("\r\n", "\n").Split('\n');
        var firstSection = Array.FindIndex(lines, l => l.StartsWith("## ", StringComparison.Ordinal));
        if (firstSection <= 0) return string.Join('\n', lines);
        var title = lines.Take(firstSection).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal));
        return (title is null ? "" : title + "\n\n") + string.Join('\n', lines[firstSection..]);
    }

    private const string ContextOff = "The context file is turned off: Ai:ContextPath is empty in appsettings.json.";

    private string? Configured(string kind) => kind == Resume ? _resume : _context;

    private string Dir(string kind) => Path.Combine(_history, kind);

    private string StoredPath(string kind, ProfileVersion v) => Path.Combine(Dir(kind), v.Id + v.Extension);

    private ProfileFileState StateLocked(string kind)
    {
        if (Configured(kind) is null) return new ProfileFileState(kind, false, null, null, null, [], null, ContextOff);
        var current = CaptureCurrent(kind);
        var versions = ReadVersions(kind);
        var currentId = current is { } cur ? versions.FirstOrDefault(v => v.Sha256 == cur.Sha)?.Id : null; // newest first
        string? text = null, note = null;
        if (kind == Context && current is { } c)
        {
            var name = Path.GetFileName(c.Path);
            switch (Path.GetExtension(c.Path).ToLowerInvariant())
            {
                case ".pdf":
                    note = $"Your context file is a PDF ({name}), which can't be edited here. Saving text here replaces it with a Markdown file; the PDF stays in the history.";
                    break;
                case ".docx":
                    text = ProfileDocument.DocxText(c.Bytes);
                    note = $"Your context file is a Word document ({name}); this is its text. Saving here replaces it with a Markdown file, and the Word file stays in the history.";
                    break;
                default:
                    text = ProfileDocument.DecodeText(c.Bytes);
                    break;
            }
        }
        return new ProfileFileState(kind, true, current is { } f ? Path.GetFileName(f.Path) : null, currentId, current?.Sha,
            [.. versions.Select(v => new ProfileVersionView(v.Id, v.FileName, v.SavedUtc, v.Size, v.Source, v.RestoredFrom, v.Id == currentId, v.Extension != ".pdf"))],
            text, note);
    }

    private readonly record struct CurrentFile(string Path, byte[] Bytes, string Sha);

    /// <summary>The file in use now (resolved like the AI features do); added to the history if the history lacks it.</summary>
    private CurrentFile? CaptureCurrent(string kind)
    {
        var path = CandidateProfile.ResolveFile(Configured(kind)!);
        if (path is null) return null;
        var (bytes, sha) = Keep(kind, path);
        return new CurrentFile(path, bytes, sha);
    }

    /// <summary>Adds a file on disk to the history unless a version with the same content is there already.</summary>
    private (byte[] Bytes, string Sha) Keep(string kind, string path)
    {
        var bytes = ProfileDocument.ReadShared(path);
        var sha = Sha(bytes);
        var versions = ReadVersions(kind);
        if (!versions.Any(v => v.Sha256 == sha))
            AddVersion(kind, bytes, Path.GetFileName(path), versions.Count == 0 ? "existing" : "outside", File.GetLastWriteTimeUtc(path), null);
        return (bytes, sha);
    }

    /// <summary>
    /// Makes <paramref name="bytes"/> the file in use: keeps every file it replaces in the history, writes it, records it as
    /// a version, and removes other files that the AI features would pick instead (e.g. resume.pdf when saving resume.docx).
    /// </summary>
    private void Replace(string kind, string ext, byte[] bytes, string versionName, string source, string? restoredFrom)
    {
        var configured = Configured(kind)!;
        var target = Target(configured, ext);
        var existing = Candidates(configured).Where(File.Exists).ToList();
        foreach (var path in existing) Keep(kind, path);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); // e.g. a new /data/ai in the Home Assistant app
            WriteAtomically(target, bytes);
        }
        catch (IOException ex) when (InUse(ex))
        {
            throw new ProfileException($"Couldn't save {Path.GetFileName(target)}: it's open in another program (Word?). Close it and try again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProfileException($"Couldn't save {Path.GetFileName(target)}: {ex.Message}");
        }
        AddVersion(kind, bytes, versionName, source, DateTime.UtcNow, restoredFrom);
        foreach (var other in existing.Where(p => !p.Equals(target, StringComparison.OrdinalIgnoreCase)))
            Delete(other, $"Saved {Path.GetFileName(target)}");
    }

    /// <summary>Deletes a file already kept in the history; <paramref name="done"/> says what already happened, for the error.</summary>
    private static void Delete(string path, string? done)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var name = Path.GetFileName(path);
            var why = ex is IOException io && InUse(io) ? "it's open in another program" : ex.Message.TrimEnd('.');
            throw new ProfileException(done is null
                ? $"Couldn't remove {name}: {why}. Close it and try again."
                : $"{done}, but couldn't remove {name} ({why}), so it's still used instead. Close it and try again.");
        }
    }

    /// <summary>
    /// The file is locked by another program (Windows sharing or lock violation). Other errors (a missing folder, no
    /// permission, a full disk) are reported as they are, not as "in use".
    /// </summary>
    private static bool InUse(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Where a file of this type goes: the configured path plus the extension, or the configured file itself.</summary>
    private static string Target(string configured, string ext)
    {
        var fixedExt = Path.GetExtension(configured).ToLowerInvariant();
        if (!CandidateProfile.FileExtensions.Contains(fixedExt)) return configured + ext;
        return fixedExt == ext ? configured : throw new ProfileException(
            $"appsettings.json points to {Path.GetFileName(configured)}, so this has to be a {fixedExt} file. " +
            "To allow any type, set Ai:ResumePath or Ai:ContextPath to a path without an extension (like ai/resume).");
    }

    /// <summary>Every file the AI features could pick for this setting.</summary>
    private static IEnumerable<string> Candidates(string configured)
    {
        yield return configured;
        if (CandidateProfile.FileExtensions.Contains(Path.GetExtension(configured).ToLowerInvariant())) yield break;
        foreach (var ext in CandidateProfile.FileExtensions) yield return configured + ext;
    }

    private List<ProfileVersion> ReadVersions(string kind)
    {
        var dir = Dir(kind);
        if (!Directory.Exists(dir)) return [];
        var list = new List<ProfileVersion>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var v = JsonSerializer.Deserialize<ProfileVersion>(File.ReadAllText(file), Json);
                if (v is not null && IdPattern().IsMatch(v.Id) && ExtensionPattern().IsMatch(v.Extension) && File.Exists(StoredPath(kind, v)))
                    list.Add(v);
            }
            catch (Exception ex) when (ex is JsonException or IOException) { } // a damaged entry is skipped, not fatal
        }
        return [.. list.OrderByDescending(v => v.SavedUtc).ThenByDescending(v => v.Id, StringComparer.Ordinal)];
    }

    private ProfileVersion AddVersion(string kind, byte[] bytes, string fileName, string source, DateTime savedUtc, string? restoredFrom)
    {
        var sha = Sha(bytes);
        var dir = Dir(kind);
        Directory.CreateDirectory(dir);
        var at = DateTime.SpecifyKind(savedUtc, DateTimeKind.Utc);
        ProfileVersion v;
        do
        {
            v = new ProfileVersion($"{at.ToString("yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture)}-{sha[..8]}",
                CleanFileName(fileName), at, bytes.LongLength, sha, source, restoredFrom);
            at = at.AddMilliseconds(1);
        }
        while (File.Exists(Path.Combine(dir, v.Id + ".json")));
        WriteAtomically(StoredPath(kind, v), bytes);
        WriteAtomically(Path.Combine(dir, v.Id + ".json"), JsonSerializer.SerializeToUtf8Bytes(v, Json));
        return v;
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Refuses files the AI features couldn't read, with a message saying what to do.</summary>
    private static void CheckContent(string ext, byte[] bytes)
    {
        switch (ext)
        {
            case ".pdf":
                if (bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).IndexOf("%PDF-"u8) < 0)
                    throw new ProfileException("That doesn't look like a PDF file.");
                break;
            case ".docx":
                string text;
                try
                {
                    text = ProfileDocument.DocxText(bytes);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    throw new ProfileException("That doesn't look like a Word document (.docx). An older .doc file needs saving as .docx first.");
                }
                if (text.Trim().Length == 0) throw new ProfileException("There's no text in that Word document, so Claude would see an empty resume.");
                break;
            default:
                if (!ProfileDocument.TryDecodeUtf8(bytes, out var decoded))
                    throw new ProfileException("That text file isn't saved as UTF-8. Save it as UTF-8 (in Notepad: Save as, Encoding UTF-8) and upload it again.");
                if (decoded.Contains('\0')) throw new ProfileException("That doesn't look like a text file.");
                if (decoded.Trim().Length == 0) throw new ProfileException("That file has no text in it.");
                break;
        }
    }

    /// <summary>A file name without folders or characters Windows doesn't allow, at most 120 characters.</summary>
    private static string CleanFileName(string name)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string([.. name.Select(ch => char.IsControl(ch) || invalid.Contains(ch) ? '_' : ch)]).Trim(' ', '.');
        var ext = Path.GetExtension(name);
        if (ext.Length > 11) ext = "";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0) stem = "file";
        if (stem.Length > 120 - ext.Length) stem = stem[..(120 - ext.Length)];
        return stem + ext;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [GeneratedRegex(@"^\d{8}T\d{9}-[0-9a-f]{8}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^\.[a-z0-9]{1,10}$")]
    private static partial Regex ExtensionPattern();
}
