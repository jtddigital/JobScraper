namespace JobScraper.Jobs;

public sealed record JobPosting
{
    /// <summary>Field names a template may map; these are also the CSV columns after FirstSeenUtc and Site.</summary>
    public static readonly string[] FieldNames = ["id", "title", "company", "location", "department", "url", "posted"];

    public required string Site { get; init; }
    public string? Id { get; init; }
    public required string Title { get; init; }
    public string? Company { get; init; }
    public string? Location { get; init; }
    public string? Department { get; init; }
    public string? Url { get; init; }
    public string? Posted { get; init; }

    /// <summary>Stable identity used to detect jobs already recorded: site + id, falling back to url, then title+location.</summary>
    public string DedupeKey => $"{Site}|{(Id ?? Url ?? $"{Title}@{Location}").Trim()}".ToLowerInvariant();

    /// <summary>The value of a template field name (id, title, ...), or null.</summary>
    public string? Get(string field) => field.ToLowerInvariant() switch
    {
        "id" => Id, "title" => Title, "company" => Company, "location" => Location,
        "department" => Department, "url" => Url, "posted" => Posted, _ => null,
    };

    /// <summary>Fields a detail lookup may fill in. Id, title and url identify the job, so they always come from the listing.</summary>
    public static readonly string[] DetailFieldNames = ["company", "location", "department", "posted"];

    /// <summary>A copy with the given non-empty values replacing the current ones (see <see cref="DetailFieldNames"/>).</summary>
    public JobPosting WithValues(IReadOnlyDictionary<string, string?> values)
    {
        string? Pick(string field, string? current) => values.TryGetValue(field, out var v) && !string.IsNullOrWhiteSpace(v) ? v : current;
        return this with
        {
            Company = Pick("company", Company), Location = Pick("location", Location),
            Department = Pick("department", Department), Posted = Pick("posted", Posted),
        };
    }

    public static JobPosting FromFields(string site, string? defaultCompany, IReadOnlyDictionary<string, string?> f) => new()
    {
        Site = site,
        Id = f.GetValueOrDefault("id"),
        Title = f.GetValueOrDefault("title") ?? "",
        Company = f.GetValueOrDefault("company") ?? defaultCompany,
        Location = f.GetValueOrDefault("location"),
        Department = f.GetValueOrDefault("department"),
        Url = f.GetValueOrDefault("url"),
        Posted = f.GetValueOrDefault("posted"),
    };
}
