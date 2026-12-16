using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Anthropic.Models.Beta.Messages;

namespace JobScraper.Matching;

/// <summary>The user's resume and optional context file: the shared start of every AI request (prompt-cached).</summary>
public sealed partial class CandidateProfile
{
    /// <summary>File types the resume and context can be, in the order they're looked for.</summary>
    public static readonly string[] FileExtensions = [".pdf", ".docx", ".md", ".txt"];

    public required ProfileDocument Resume { get; init; }
    public ProfileDocument? Context { get; init; }

    /// <summary>Changes when either file changes. Cached AI results are tied to it, so editing your resume re-runs analysis.</summary>
    public required string Hash { get; init; }

    /// <summary>Loads the files. Throws <see cref="FileNotFoundException"/> with guidance when the resume is missing.</summary>
    public static CandidateProfile Load(string resumePath, string? contextPath)
    {
        var resumeFile = ResolveFile(resumePath) ?? throw new FileNotFoundException(
            $"No resume found at '{resumePath}' (tried {string.Join(", ", FileExtensions)}). Upload one under Resume & context in the web UI, put it there, or set Ai:ResumePath in appsettings.json.");
        var contextFile = contextPath is null ? null : ResolveFile(contextPath);

        var resume = ProfileDocument.Load(resumeFile);
        var context = contextFile is null ? null : ProfileDocument.Load(contextFile);

        using var sha = SHA256.Create();
        var bytes = resume.Bytes.Concat(context?.Bytes ?? []).ToArray();
        var hash = Convert.ToHexString(sha.ComputeHash(bytes))[..12].ToLowerInvariant();
        return new CandidateProfile { Resume = resume, Context = context, Hash = hash };
    }

    /// <summary>
    /// The resume and context blocks that open every request's user message. The last one carries the cache breakpoint, so
    /// after the first request in a run the system prompt, resume and context are read from the prompt cache.
    /// </summary>
    public List<BetaContentBlockParam> PrefixBlocks()
    {
        var blocks = new List<BetaContentBlockParam> { Resume.ToBlock("Resume", "resume", cache: Context is null) };
        if (Context is not null) blocks.Add(Context.ToBlock("Context file", "context", cache: true));
        return blocks;
    }

    /// <summary>The file a setting refers to: the path itself, or else the first of path.pdf, .docx, .md, .txt that exists.</summary>
    public static string? ResolveFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path)) return path;
        return FileExtensions.Select(ext => path + ext).FirstOrDefault(File.Exists);
    }
}

/// <summary>One input file: a PDF (sent as a document block) or text (DOCX/MD/TXT).</summary>
public sealed partial class ProfileDocument
{
    public required string FileName { get; init; }
    public required byte[] Bytes { get; init; }
    public bool IsPdf { get; init; }
    public string? Text { get; init; }

    static ProfileDocument() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static ProfileDocument Load(string path)
    {
        var bytes = ReadShared(path);
        var name = Path.GetFileName(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".pdf":
                return new ProfileDocument { FileName = name, Bytes = bytes, IsPdf = true };
            case ".docx":
                try
                {
                    return new ProfileDocument { FileName = name, Bytes = bytes, Text = DocxText(bytes) };
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"{path}: {ex.Message}", ex);
                }
            default:
                return new ProfileDocument { FileName = name, Bytes = bytes, Text = DecodeText(bytes) };
        }
    }

    /// <summary>Reads a file even while another program (Word, an editor) has it open.</summary>
    public static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Text of a .md/.txt file: UTF-8 (a byte-order mark is dropped), or Windows-1252 when it isn't valid UTF-8.</summary>
    public static string DecodeText(byte[] bytes) =>
        TryDecodeUtf8(bytes, out var text) ? text : Encoding.GetEncoding(1252).GetString(bytes);

    public static bool TryDecodeUtf8(byte[] bytes, out string text)
    {
        var bom = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, bom, bytes.Length - bom);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    /// <summary>The file as a content block; <paramref name="cache"/> puts the prompt-cache breakpoint on it.</summary>
    public BetaContentBlockParam ToBlock(string title, string tag, bool cache)
    {
        if (IsPdf)
        {
            var source = new BetaBase64PdfSource { Data = Convert.ToBase64String(Bytes) };
            return cache
                ? new BetaRequestDocumentBlock { Source = source, Title = title, CacheControl = new BetaCacheControlEphemeral() }
                : new BetaRequestDocumentBlock { Source = source, Title = title };
        }
        var text = $"<{tag}>\n{Text}\n</{tag}>";
        return cache
            ? new BetaTextBlockParam { Text = text, CacheControl = new BetaCacheControlEphemeral() }
            : new BetaTextBlockParam { Text = text };
    }

    /// <summary>Rough token count for cost estimates (PDF pages cost more than their text; ~1,500 tokens per 100 KB is a fair guess).</summary>
    public int EstimatedTokens => IsPdf ? Math.Max(1500, Bytes.Length / 70) : (Text?.Length ?? 0) / 4 + 20;

    [GeneratedRegex(@"<w:t(?:\s[^>]*)?>(.*?)</w:t>|<w:tab/>|<w:br/>|</w:p>", RegexOptions.Singleline)]
    private static partial Regex DocxTokens();

    /// <summary>Plain text of a .docx (paragraphs, tabs and line breaks kept). Throws InvalidDataException for other files.</summary>
    public static string DocxText(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("This is not a Word document.");
        if (entry.Length > 50_000_000) throw new InvalidDataException("This Word document is too large.");
        using var reader = new StreamReader(entry.Open());
        var xml = reader.ReadToEnd();
        var sb = new StringBuilder();
        foreach (Match m in DocxTokens().Matches(xml))
        {
            if (m.Groups[1].Success) sb.Append(WebUtility.HtmlDecode(m.Groups[1].Value));
            else if (m.Value == "<w:tab/>") sb.Append('\t');
            else sb.Append('\n');
        }
        return sb.ToString().Trim();
    }
}
