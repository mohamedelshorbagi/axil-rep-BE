using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;

namespace AxilRep.Api.OpenApi;

/// <summary>
/// OpenAPI document (/openapi/v1.json) and Swagger UI (/swagger).
/// Both are served only when <c>OpenApi:Enabled</c> is true; it defaults to true in Development and false elsewhere,
/// so a production deployment does not list every endpoint unless the company turns it on.
/// </summary>
public static class ApiDocs
{
    public const string SectionKey = "OpenApi:Enabled";
    private const string BearerScheme = "Bearer";

    public static bool IsEnabled(WebApplicationBuilder builder) =>
        builder.Configuration.GetValue<bool?>(SectionKey) ?? builder.Environment.IsDevelopment();

    public static IServiceCollection AddApiDocs(this IServiceCollection services) =>
        services.AddOpenApi(o =>
        {
            o.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                doc.Components.SecuritySchemes[BearerScheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Description = "Access token from POST /auth/login (without the 'Bearer ' prefix)."
                };
                return Task.CompletedTask;
            });

            // Mark only endpoints that need a token, so Swagger UI shows the lock where it applies and sends the token there.
            o.AddOperationTransformer((op, ctx, _) =>
            {
                var metadata = ctx.Description.ActionDescriptor.EndpointMetadata;
                if (metadata.OfType<IAllowAnonymous>().Any() || !metadata.OfType<IAuthorizeData>().Any())
                    return Task.CompletedTask;

                op.Security ??= [];
                op.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(BearerScheme, ctx.Document)] = []
                });
                return Task.CompletedTask;
            });
        });

    public static WebApplication MapApiDocs(this WebApplication app)
    {
        app.MapOpenApi().AllowAnonymous();
        app.UseSwaggerUI(o =>
        {
            o.SwaggerEndpoint("/openapi/v1.json", "API v1");
            o.RoutePrefix = "swagger";
            o.DocumentTitle = "API documentation";
            o.EnablePersistAuthorization();
        });
        return app;
    }
}
