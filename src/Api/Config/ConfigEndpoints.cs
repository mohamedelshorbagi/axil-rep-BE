using AxilRep.Application.Config;

namespace AxilRep.Api.Config;

public static class ConfigEndpoints
{
    public static void MapConfigEndpoints(this WebApplication app)
    {
        // Anonymous on purpose: the login page needs the company name, logo, colour and languages before sign-in.
        app.MapGet("/config", async (CompanyConfigService config, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=60";
            return Results.Ok(await config.GetPublicAsync(ct));
        }).WithTags("Config").AllowAnonymous();
    }
}
