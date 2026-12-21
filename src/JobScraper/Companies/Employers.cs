using JobScraper.Data;
using JobScraper.Jobs;

namespace JobScraper.Companies;

public sealed record EmployerSummary(string Key, string Name, long Jobs, long Open, DateTime? LastFoundUtc, string Via, string? CareersUrl);

public sealed record EmployerJob(string Key, string Title, string? Location, string? Url, DateTime? FirstSeenUtc, string? Status);

public sealed record EmployerDetail(EmployerSummary Summary, List<string> Names, List<EmployerJob> Jobs, string? Notes);

/// <summary>
/// Employers whose jobs came only through a job search (Adzuna), not set up as companies: grouped by company (ignoring
/// punctuation and suffixes, as the duplicate check does), with what's known about them, such as their careers page.
/// </summary>
public sealed class Employers(JobDb db)
{
    private sealed record Row(string Company, long Jobs, long Open, string? LastFound, string Via);

    private List<Row> Rows()
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, """
            SELECT company, count(*), sum(removed_utc IS NULL), max(first_seen_utc), group_concat(DISTINCT via)
            FROM jobs WHERE via IS NOT NULL AND ifnull(company, '') <> '' GROUP BY company
            """);
        using var r = cmd.ExecuteReader();
        var rows = new List<Row>();
        while (r.Read()) rows.Add(new Row(r.GetString(0), r.GetInt64(1), r.GetInt64(2), JobDb.Str(r, 3), JobDb.Str(r, 4) ?? ""));
        return rows;
    }

    private Dictionary<string, (string? Careers, string? Notes)> Known()
    {
        using var c = db.Open();
        using var cmd = JobDb.Command(c, "SELECT key, careers_url, notes FROM employers");
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, (string?, string?)>();
        while (r.Read()) d[r.GetString(0)] = (JobDb.Str(r, 1), JobDb.Str(r, 2));
        return d;
    }

    /// <summary>The employers, most jobs first, leaving out companies already set up (by name).</summary>
    public List<EmployerSummary> List(CatalogSnapshot snapshot)
    {
        var configured = snapshot.Entries.Select(e => DuplicateJobs.CompanyKey(e.Company ?? e.Name)).ToHashSet();
        var known = Known();
        return [.. Rows().GroupBy(r => DuplicateJobs.CompanyKey(r.Company))
            .Where(g => g.Key.Length > 0 && !configured.Contains(g.Key))
            .Select(g =>
            {
                var name = g.OrderByDescending(r => r.Jobs).First().Company;
                known.TryGetValue(g.Key, out var k);
                return new EmployerSummary(g.Key, name, g.Sum(r => r.Jobs), g.Sum(r => r.Open),
                    g.Select(r => JobDb.ParseStamp(r.LastFound)).Max(), string.Join(", ", g.SelectMany(r => r.Via.Split(',')).Distinct()), k.Careers);
            })
            .OrderByDescending(e => e.Open).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public EmployerDetail? Detail(string name, CatalogSnapshot snapshot)
    {
        var key = DuplicateJobs.CompanyKey(name);
        var summary = List(snapshot).FirstOrDefault(e => e.Key == key);
        if (summary is null) return null;
        var names = Rows().Where(r => DuplicateJobs.CompanyKey(r.Company) == key).Select(r => r.Company).ToList();
        using var c = db.Open();
        var jobs = new List<EmployerJob>();
        var p = string.Join(",", names.Select((_, i) => "$n" + i));
        using (var cmd = JobDb.Command(c, $"""
            SELECT job_key, title, location, url, first_seen_utc, status FROM jobs
            WHERE via IS NOT NULL AND company IN ({p}) ORDER BY removed_utc IS NOT NULL, first_seen_utc DESC LIMIT 40
            """, null, [.. names.Select((n, i) => ("$n" + i, (object?)n))]))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                jobs.Add(new EmployerJob(r.GetString(0), r.GetString(1), JobDb.Str(r, 2), JobDb.Str(r, 3), JobDb.ParseStamp(JobDb.Str(r, 4)), JobDb.Str(r, 5)));
        Known().TryGetValue(key, out var k);
        return new EmployerDetail(summary, names, jobs, k.Notes);
    }

    /// <summary>Saves (or clears) an employer's careers page and a note on how it was found.</summary>
    public void Save(string name, string? careersUrl, string? notes)
    {
        var key = DuplicateJobs.CompanyKey(name);
        if (key.Length == 0) throw new CompanyException("Which employer?");
        careersUrl = string.IsNullOrWhiteSpace(careersUrl) ? null : careersUrl.Trim();
        if (careersUrl is not null && !(Uri.TryCreate(careersUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
            throw new CompanyException("The careers page must be a web address (https://…).");
        using var c = db.Open();
        JobDb.Exec(c, """
            INSERT INTO employers(key, name, careers_url, notes, updated_utc) VALUES($k, $n, $u, $notes, $now)
            ON CONFLICT(key) DO UPDATE SET name = $n, careers_url = $u, notes = coalesce($notes, notes), updated_utc = $now
            """, null, ("$k", key), ("$n", name.Trim()), ("$u", careersUrl), ("$notes", notes), ("$now", JobDb.Stamp(DateTime.UtcNow)));
    }
}
