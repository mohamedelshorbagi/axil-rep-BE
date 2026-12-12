using System.Net;
using AxilRep.Api.Cors;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace AxilRep.Tests;

public sealed class CorsApiFactory : ApiFactory
{
    public const string WebOrigin = "http://localhost:4200";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Cors:AllowedOrigins:0", WebOrigin + "/");   // a trailing slash is tolerated
    }
}

public class CorsTests(CorsApiFactory factory) : IClassFixture<CorsApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static HttpRequestMessage Preflight(string path, string origin, string method)
    {
        var req = new HttpRequestMessage(HttpMethod.Options, path);
        req.Headers.Add("Origin", origin);
        req.Headers.Add("Access-Control-Request-Method", method);
        req.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        return req;
    }

    [Fact]
    public async Task Preflight_from_the_web_app_is_allowed_without_a_token_even_on_a_protected_route()
    {
        var r = await _client.SendAsync(Preflight("/me", CorsApiFactory.WebOrigin, "GET"));
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal(CorsApiFactory.WebOrigin, Assert.Single(r.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Contains("authorization", string.Join(",", r.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);
        Assert.False(r.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task Response_to_the_web_app_names_the_origin_and_exposes_the_download_file_name()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/health");
        req.Headers.Add("Origin", CorsApiFactory.WebOrigin);
        var r = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(CorsApiFactory.WebOrigin, Assert.Single(r.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Contains("Content-Disposition", string.Join(",", r.Headers.GetValues("Access-Control-Expose-Headers")));
    }

    [Fact]
    public async Task Other_origins_get_no_cors_headers()
    {
        var r = await _client.SendAsync(Preflight("/me", "https://evil.example", "GET"));
        Assert.False(r.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Without_configured_origins_nothing_cross_origin_is_allowed()
    {
        using var plain = new ApiFactory();
        var r = await plain.CreateClient().SendAsync(Preflight("/me", CorsApiFactory.WebOrigin, "GET"));
        Assert.False(r.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("localhost:4200")]
    [InlineData("http://localhost:4200/app")]
    [InlineData("ftp://files.example")]
    public void A_value_that_is_not_an_origin_is_refused_at_startup(string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Cors:AllowedOrigins:0"] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => ApiCors.AllowedOrigins(config));
    }
}
