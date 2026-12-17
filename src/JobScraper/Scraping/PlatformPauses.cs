using System.Text.Json;
using JobScraper.Data;

namespace JobScraper.Scraping;

/// <summary>Keeps <see cref="HostGroups"/>' pauses in the database, so a restart doesn't send requests to a platform that refused.</summary>
public static class PlatformPauses
{
    public const string SettingKey = "platform_pauses";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Restore(JobDb db)
    {
        try
        {
            if (db.GetSetting(SettingKey) is { Length: > 0 } json && JsonSerializer.Deserialize<List<PlatformPause>>(json, Json) is { } saved)
                HostGroups.Restore(saved.Where(p => p.UntilUtc > DateTime.UtcNow - TimeSpan.FromDays(1)));
        }
        catch (JsonException)
        {
            // An unreadable record is dropped.
        }
    }

    public static void Save(JobDb db)
    {
        try
        {
            db.SetSetting(SettingKey, JsonSerializer.Serialize(HostGroups.All, Json));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Saved again with the next change.
        }
    }
}
