using JobScraper.Companies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace JobScraper.Web;

public sealed record AdzunaKeyRequest(string? AppId, string? AppKey, string? Country);
public sealed record AdzunaSearchesRequest(string? Country, int? Days, List<AdzunaSearch>? Searches);

/// <summary>Settings › Adzuna: the app ID and key (write-only: only the ID and the key's last 4 characters come back) and the searches.</summary>
public static class AdzunaApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/settings/adzuna", (AdzunaCredentials keys, AdzunaSearches searches) => Results.Ok(State(keys, searches)));
        api.MapPost("/settings/adzuna/key", (AdzunaCredentials keys, AdzunaSearches searches, AdzunaKeyRequest req) =>
            Change(() => keys.Save(req.AppId, req.AppKey), keys, searches));
        api.MapPost("/settings/adzuna/key/remove", (AdzunaCredentials keys, AdzunaSearches searches) => Change(keys.Remove, keys, searches));
        api.MapPost("/settings/adzuna/key/check", async (AdzunaCredentials keys, AdzunaKeyRequest req, CancellationToken ct) =>
        {
            var (ok, message) = await keys.CheckAsync(req.AppId, req.AppKey, string.IsNullOrWhiteSpace(req.Country) ? "us" : req.Country.Trim().ToLowerInvariant(), ct);
            return Results.Ok(new { ok, message });
        });
        api.MapPost("/settings/adzuna/searches", (AdzunaCredentials keys, AdzunaSearches searches, AdzunaSearchesRequest req) =>
            Change(() => searches.Save(req.Country, req.Days, req.Searches ?? []), keys, searches));
    }

    private static object State(AdzunaCredentials keys, AdzunaSearches searches) => new
    {
        key = keys.Status(), searches = searches.Read(), countries = AdzunaSearches.Countries, site = AdzunaSearches.SiteName,
    };

    private static IResult Change(Action change, AdzunaCredentials keys, AdzunaSearches searches)
    {
        try
        {
            change();
            return Results.Ok(State(keys, searches));
        }
        catch (CompanyException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static IResult Change(Func<object> change, AdzunaCredentials keys, AdzunaSearches searches) => Change(() => { change(); }, keys, searches);
}
