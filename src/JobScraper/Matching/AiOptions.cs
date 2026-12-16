namespace JobScraper.Matching;

/// <summary>Settings for the AI commands (appsettings.json, section "Ai").</summary>
public sealed class AiOptions
{
    public const string Section = "Ai";

    /// <summary>
    /// Your resume. Relative paths are from the app folder. Without an extension, the first of .pdf, .docx, .md, .txt that
    /// exists is used. PDFs are sent to Claude as documents; DOCX/MD/TXT as text.
    /// </summary>
    public string ResumePath { get; set; } = "ai/resume";

    /// <summary>Optional file describing what you are looking for (roles, location, seniority, pay, deal-breakers ...).</summary>
    public string ContextPath { get; set; } = "ai/context";

    /// <summary>
    /// Where earlier versions of the resume and context are kept. The web UI saves a version for every upload, edit and
    /// restore, and copies in a file changed outside JobScraper the next time it's used.
    /// </summary>
    public string HistoryPath { get; set; } = "ai/history";

    /// <summary>Model for analyzing shortlisted postings.</summary>
    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>
    /// Model for title-only screening: high volume, simple classification, so Claude Haiku 5.5 (about 1/40th the cost of
    /// Opus 5.5). Set claude-opus-5-5 here if you want its judgement on titles too.
    /// </summary>
    public string TitleModel { get; set; } = "claude-haiku-5-5";

    /// <summary>low / medium / high: how much the model thinks. Classification of titles does well at low.</summary>
    public string TitleEffort { get; set; } = "low";

    public string AnalysisEffort { get; set; } = "medium";

    /// <summary>Titles per request when screening; the resume and context are sent once per request and read from the prompt cache.</summary>
    public int TitleBatchSize { get; set; } = 120;

    /// <summary>Requests in flight at once.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>
    /// Automatic title screening (turned on in the web UI) stops for the day once its runs would cost more than this, in US
    /// dollars at list prices. Screening is about $0.03 per 1,000 titles on Claude Haiku 5.5.
    /// </summary>
    public double AutoScreenDailyLimitUsd { get; set; } = 0.50;

    /// <summary>The most titles one automatic run screens; the rest wait for the next run.</summary>
    public int AutoScreenMaxTitles { get; set; } = 2000;

    /// <summary>Posting text longer than this is cut (and the cut is reported); real postings are far shorter.</summary>
    public int MaxPostingChars { get; set; } = 60000;
}
