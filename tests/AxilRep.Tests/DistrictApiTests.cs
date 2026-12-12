using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

/// <summary>Sign-in and permission checks of the district manager routes (the rules behind them are tested against PostgreSQL in DistrictTests).</summary>
public class DistrictApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Guid Id = Guid.NewGuid();

    /// <summary>Every new route with the permissions that open it.</summary>
    public static TheoryData<string, string, string> Routes => new()
    {
        { "GET", "/district/dashboard?month=2026-11", "district.view" },
        { "GET", "/samples/allocations?month=2026-11", "samples.manage" },
        { "PUT", "/samples/allocations", "samples.manage" },
        { "GET", "/samples/requests", "samples.manage" },
        { "POST", $"/samples/requests/{Id}/decision", "samples.manage" },
        { "GET", "/samples/report?from=2026-11-01&to=2026-11-30", "samples.manage" },
        { "GET", "/pharmacies/areas", "pharmacies.view" },
        { "GET", "/pharmacies/linked", "pharmacies.view" },
        { "POST", "/pharmacies/linked", "pharmacies.manage" },
        { "GET", "/joint-visits?skip=0&take=20", "joint_visits.manage" },
        { "POST", $"/joint-visits/{Id}/confirm", "joint_visits.manage" },
        { "POST", $"/joint-visits/{Id}/propose", "joint_visits.manage" },
        { "GET", $"/visits/{Id}/presentations", "field.rep" },
    };

    private async Task<string> TokenAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, ["global"]);
        var r = await factory.CreateClient().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> SendAsync(string method, string url, string? token)
    {
        var r = new HttpRequestMessage(new HttpMethod(method), url) { Content = method is "POST" or "PUT" ? JsonContent.Create(new { }) : null };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return factory.CreateClient().SendAsync(r);
    }

    [Theory, MemberData(nameof(Routes))]
    public async Task Each_route_needs_sign_in_and_its_permission(string method, string url, string permission)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(method, url, null)).StatusCode);
        // a signed-in user holding every other district permission is still refused
        var others = new[] { "district.view", "samples.manage", "pharmacies.view", "pharmacies.manage", "joint_visits.manage", "field.rep" }
            .Where(p => p != permission && !(permission == "pharmacies.manage" && p == "pharmacies.view")).ToArray();
        if (permission == "joint_visits.manage") others = others.Where(p => p != "field.rep").ToArray(); // a rep may read their own list, never decide
        if (permission == "field.rep") others = others.Where(p => p != "joint_visits.manage").ToArray();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(method, url, await TokenAsync(others))).StatusCode);
    }

    [Fact]
    public async Task Adding_a_pharmacy_needs_the_manage_permission_not_only_view()
    {
        var viewer = await TokenAsync("pharmacies.view");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("POST", "/pharmacies/linked", viewer)).StatusCode);
    }
}
