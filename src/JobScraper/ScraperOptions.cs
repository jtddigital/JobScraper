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

    /// <summary>Default minutes between checks of a site (12 hours: twice a day); a template's intervalMinutes overrides it.</summary>
    public int DefaultIntervalMinutes { get; set; } = 720;

    /// <summary>
    /// No site is checked more often than this, whatever its own intervalMinutes says (12 hours: at most twice a day).
    /// Career sites refuse clients that ask too often; new jobs stay open for weeks, so twice a day loses nothing.
    /// </summary>
    public int MinIntervalMinutes { get; set; } = 720;

    /// <summary>Minutes between checks of a site with this intervalMinutes (null: the default), never below the minimum.</summary>
    public int IntervalFor(int? siteMinutes) => Math.Max(Math.Max(1, MinIntervalMinutes), siteMinutes ?? DefaultIntervalMinutes);

    /// <summary>How often the scheduler wakes to check which sites are due.</summary>
    public int TickSeconds { get; set; } = 30;

    public int MaxConcurrency { get; set; } = 4;

    public int RequestTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Sent with every request to the career sites: says it's JobScraper (it doesn't pretend to be a browser). A site whose
    /// bot check refuses it is left alone for a while rather than worked around (see Scraping/HostGroups.cs).
    /// </summary>
    public string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) JobScraper/1.0";
}
