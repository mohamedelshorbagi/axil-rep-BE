namespace AxilRep.Api.Cors;

/// <summary>
/// Lets the browser apps on other origins (the Angular web app, e.g. http://localhost:4200 in development) call the API.
/// Origins are per deployment: <c>Cors:AllowedOrigins</c> (exact origins such as https://app.company.example).
/// With none configured no cross-origin call is allowed, which suits a deployment that serves the web app from the same origin.
/// Tokens travel in the Authorization header, not in cookies, so credentials are not allowed.
/// </summary>
public static class ApiCors
{
    public const string SectionKey = "Cors:AllowedOrigins";
    private const string PolicyName = "web-apps";

    public static IServiceCollection AddApiCors(this IServiceCollection services, IConfiguration config)
    {
        var origins = AllowedOrigins(config);
        services.AddCors(o => o.AddPolicy(PolicyName, p => p
            .WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("Content-Disposition")      // file and CSV downloads carry their name here
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
        return services;
    }

    public static WebApplication UseApiCors(this WebApplication app)
    {
        app.UseCors(PolicyName);
        return app;
    }

    public static string[] AllowedOrigins(IConfiguration config)
    {
        var origins = (config.GetSection(SectionKey).Get<string[]>() ?? [])
            .Select(o => o.Trim().TrimEnd('/'))
            .Where(o => o.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var o in origins)
            if (o == "*" || !Uri.TryCreate(o, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.PathAndQuery != "/")
                throw new InvalidOperationException($"{SectionKey}: '{o}' is not an origin. Use scheme://host[:port], for example https://app.company.example; '*' is not accepted.");

        return origins;
    }
}
