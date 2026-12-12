using System.Net;
using System.Text.Json;

namespace AxilRep.Tests;

public sealed class ApiDocsDisabledFactory : ApiFactory
{
    protected override bool ApiDocsEnabled => false;
}

public class ApiDocsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Swagger_ui_is_served_without_a_token()
    {
        var r = await _client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("swagger-ui", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Document_declares_bearer_auth_only_on_protected_operations()
    {
        var doc = JsonDocument.Parse(await _client.GetStringAsync("/openapi/v1.json")).RootElement;

        var scheme = doc.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        Assert.Equal("http", scheme.GetProperty("type").GetString());
        Assert.Equal("bearer", scheme.GetProperty("scheme").GetString());

        var paths = doc.GetProperty("paths");
        Assert.True(paths.GetProperty("/me").GetProperty("get").TryGetProperty("security", out _));        // needs a token
        Assert.False(paths.GetProperty("/auth/login").GetProperty("post").TryGetProperty("security", out _)); // anonymous
    }
}

public class ApiDocsOffTests(ApiDocsDisabledFactory factory) : IClassFixture<ApiDocsDisabledFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Theory]
    [InlineData("/openapi/v1.json")]
    [InlineData("/swagger/index.html")]
    public async Task Nothing_is_served_when_switched_off(string path) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(path)).StatusCode);
}
