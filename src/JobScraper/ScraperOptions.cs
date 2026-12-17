namespace JobScraper;

public sealed class ScraperOptions
{
    public const string Section = "Scraper";

    /// <summary>Folder of site templates (one or more sites per *.json). Re-read every cycle, so edits apply without a restart.</summary>
    public string SitesDirectory { get; set; } = "sites";

    /// <summary>Folder of shared presets (greenhouse.json, lever.json, ...) that site files can reference.</summary>
    public string PresetsDirectory { get; set; } = "presets";

    /// <summary>Optional folder of your own site templates; a site here replaces a shipped site with the same name.</summary>
    public string ExtraSitesDirectory { get; set; } = "";

    /// <summary>Optional folder of your own presets; a preset here replaces the shipped preset with the same name.</summary>
    public string ExtraPresetsDirectory { get; set; } = "";

    /// <summary>The database with every job, AI result, automation and saved view.</summary>
    public string Database { get; set; } = "output/jobscraper.db";

    /// <summary>
    /// The CSV export of all jobs (rewritten by the scheduled export). On the first start with the database, the jobs in it
    /// (and the other files next to it) are imported.
    /// </summary>
    public string OutputCsv { get; set; } = "output/jobs.csv";

    /// <summary>Default minutes between polls of a site; a template's intervalMinutes overrides it.</summary>
    public int DefaultIntervalMinutes { get; set; } = 60;

    /// <summary>How often the scheduler wakes to check which sites are due.</summary>
    public int TickSeconds { get; set; } = 30;

    public int MaxConcurrency { get; set; } = 4;

    public int RequestTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Sent with every request to the career sites. A browser's: some sites (Workday, behind Cloudflare) refuse clients that
    /// don't look like one.
    /// </summary>
    public string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
}
