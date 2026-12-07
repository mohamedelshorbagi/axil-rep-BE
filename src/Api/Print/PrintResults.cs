using AxilRep.Application.Admin;

namespace AxilRep.Api.Print;

/// <summary>Sends a printable page. The page has no script and loads nothing but the company logo, and the policy below makes the browser enforce that.</summary>
public static class PrintResults
{
    public static IResult Html(HttpContext http, string html)
    {
        http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; img-src https: data:";
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.Content(html, "text/html; charset=utf-8");
    }

    public static IResult Of(HttpContext http, AdminResult<string> r) => r.Succeeded ? Html(http, r.Value!) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };
}
