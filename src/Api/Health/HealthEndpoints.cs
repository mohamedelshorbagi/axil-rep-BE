using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Api.Health;

/// <summary>
/// Probes for the container platform. /health/live says the process is up and never touches the database (restart the container when it fails).
/// /health/ready says the company database answers and has been migrated (stop sending traffic while it fails). Neither reveals more than a short reason.
/// </summary>
public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).AllowAnonymous();
        app.MapGet("/health/ready", async (AxilDbContext db, CancellationToken ct) =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var migrated = await db.Database.SqlQuery<bool>($"""SELECT to_regclass('public.app_user') IS NOT NULL AS "Value" """).SingleAsync(timeout.Token);
                return migrated
                    ? Results.Ok(new { status = "ready" })
                    : Results.Json(new { status = "not_ready", reason = "database_not_migrated" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Results.Json(new { status = "not_ready", reason = "database_unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).AllowAnonymous();
    }
}
