using AxilRep.Api.Frequency;
using AxilRep.Api.CoreRate;
using System.Threading.RateLimiting;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Api.Config;
using AxilRep.Api.Cors;
using AxilRep.Api.Health;
using AxilRep.Api.Catalog;
using AxilRep.Api.MasterData;
using AxilRep.Api.Marketing;
using AxilRep.Api.Notifications;
using AxilRep.Api.OpenApi;
using AxilRep.Api.Returns;
using AxilRep.Api.Targets;
using AxilRep.Api.Points;
using AxilRep.Api.Offers;
using AxilRep.Api.Samples;
using AxilRep.Api.Decks;
using AxilRep.Api.FieldWork;
using AxilRep.Api.Reports;
using AxilRep.Api.Sync;
using AxilRep.Api.Forecast;
using AxilRep.Api.Files;
using AxilRep.Api.Deliveries;
using AxilRep.Api.District;
using AxilRep.Api.Visits;
using AxilRep.Api.Suggestions;
using AxilRep.Api.PharmacyStock;
using AxilRep.Api.SalesAreas;
using AxilRep.Api.Pricing;
using AxilRep.Api.Doctors;
using AxilRep.Api.Plans;
using AxilRep.Api.Fulfilment;
using AxilRep.Api.Inventory;
using AxilRep.Api.Orders;
using AxilRep.Api.Registrations;
using AxilRep.Application.Registrations;
using AxilRep.Application.Auth;
using AxilRep.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

// "dotnet AxilRep.Api.dll --generate-vapid-keys" prints a new key pair for Push:WebPush and exits (run it once per company, keep the private key secret)
if (args.Contains("--generate-vapid-keys"))
{
    var (publicKey, privateKey) = AxilRep.Infrastructure.Notifications.WebPush.WebPushCrypto.GenerateVapidKeys();
    Console.WriteLine($"Push__WebPush__PublicKey={publicKey}");
    Console.WriteLine($"Push__WebPush__PrivateKey={privateKey}");
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddSingleton<ITokenIssuer, JwtTokenIssuer>();

var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidIssuer = auth.Issuer,
        ValidAudience = auth.Audience,
        IssuerSigningKey = JwtTokenIssuer.Key(auth),
        NameClaimType = "name",
        RoleClaimType = JwtTokenIssuer.RoleClaim,
        ClockSkew = TimeSpan.FromSeconds(30)
    };
});
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddSingleton<IAuthorizationHandler, PermissionHandler>();

var registrationOptions = builder.Configuration.GetSection(RegistrationOptions.SectionName).Get<RegistrationOptions>() ?? new RegistrationOptions();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(AuthEndpoints.LoginRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = auth.LoginRateLimitPerMinute, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy(RegistrationEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = registrationOptions.RateLimitPerHour, Window = TimeSpan.FromHours(1) }));
});

builder.Services.AddApiCors(builder.Configuration);

var apiDocsEnabled = ApiDocs.IsEnabled(builder);
if (apiDocsEnabled) builder.Services.AddApiDocs();

var app = builder.Build();

// Behind a reverse proxy the client address (audit log, rate limits) is in X-Forwarded-For. Only trust it when the deployment says a proxy is in front.
if (builder.Configuration.GetValue<bool>("Hosting:TrustForwardedHeaders"))
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    app.UseForwardedHeaders(forwarded);
}

// Before rate limits and authentication, so a preflight (OPTIONS) is answered without a token and does not use up a rate limit.
app.UseApiCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

if (apiDocsEnabled) app.MapApiDocs();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapHealthEndpoints();
app.MapAuthEndpoints();
app.MapConfigEndpoints();
app.MapNotificationEndpoints();
app.MapAdminEndpoints();
app.MapPricingEndpoints();
app.MapMasterDataEndpoints();
app.MapCatalogEndpoints();
app.MapRegistrationEndpoints();
app.MapOrderEndpoints();
app.MapInventoryEndpoints();
app.MapFulfilmentEndpoints();
app.MapDoctorEndpoints();
app.MapPlanEndpoints();
app.MapPharmacySmsEndpoints();
app.MapSalesAreaEndpoints();
app.MapMarketingEndpoints();
app.MapReturnEndpoints();
app.MapTargetEndpoints();
app.MapPointsEndpoints();
app.MapOfferEndpoints();
app.MapSampleEndpoints();
app.MapDeckEndpoints();
app.MapPharmacyStockEndpoints();
app.MapFieldWorkEndpoints();
app.MapSyncEndpoints();
app.MapReportEndpoints();
app.MapCoreRateEndpoints();
app.MapFrequencyEndpoints();
app.MapForecastEndpoints();
app.MapSuggestionEndpoints();
app.MapFileEndpoints();
app.MapVisitEndpoints();
app.MapDeliveryEndpoints();
app.MapDistrictEndpoints();

app.Run();

public partial class Program;
