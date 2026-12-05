using AxilRep.Application.Config;

namespace AxilRep.Api.Admin;

/// <summary>Answers 404 when a module is switched off (or unknown), so a disabled feature looks absent to every client.</summary>
public static class RequireModuleFilter
{
    public static TBuilder RequireModule<TBuilder>(this TBuilder builder, string moduleCode) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
            await IsEnabledAsync(ctx.HttpContext, moduleCode) ? await next(ctx) : Results.NotFound());

    public static async Task<bool> IsEnabledAsync(HttpContext http, string moduleCode)
    {
        var store = http.RequestServices.GetRequiredService<ICompanyConfigStore>();
        var modules = await store.GetModulesAsync(http.RequestAborted);
        return modules.Any(m => m.Code == moduleCode && m.Enabled);
    }
}
