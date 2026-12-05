using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Registrations;
using AxilRep.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class RegistrationApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryRegistrationStore _store = new();
    private readonly InMemoryDocumentStorage _files = new();
    private readonly Guid _area = Guid.NewGuid();
    private HttpClient? _client;

    internal static HttpClient Build(ApiFactory f, InMemoryRegistrationStore store, InMemoryDocumentStorage files, Action<IWebHostBuilder>? configure = null) =>
        f.WithWebHostBuilder(b =>
        {
            configure?.Invoke(b);
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IRegistrationStore>(); s.AddSingleton<IRegistrationStore>(store);
                s.RemoveAll<IDocumentStorage>(); s.AddSingleton<IDocumentStorage>(files);
                s.RemoveAll<AxilRep.Application.Config.ICompanyConfigStore>(); s.AddSingleton<AxilRep.Application.Config.ICompanyConfigStore>(new FakeConfigStore());
            });
        }).CreateClient();

    private HttpClient Client()
    {
        _store.Areas.Add(_area);
        return _client ??= Build(factory, _store, _files);
    }

    internal static MultipartFormDataContent Form(Guid area, string phone = "01001234567", bool withDocs = true, byte[]? license = null)
    {
        var f = new MultipartFormDataContent
        {
            { new StringContent(phone), "phone" }, { new StringContent("Al Amal"), "name" }, { new StringContent("Dr Mona"), "ownerName" },
            { new StringContent("L-1"), "licenseNo" }, { new StringContent("CR-1"), "commercialRegister" }, { new StringContent("T-1"), "taxNo" },
            { new StringContent(area.ToString()), "areaId" }, { new StringContent("12 Street"), "address" },
            { new StringContent("30.05"), "latitude" }, { new StringContent("31.23"), "longitude" }
        };
        if (withDocs)
        {
            f.Add(File(license ?? RegistrationServiceTests.Png, "image/png"), "license", "l.png");
            f.Add(File(RegistrationServiceTests.Pdf, "application/pdf"), "commercialRegister", "c.pdf");
            f.Add(File(RegistrationServiceTests.Jpg, "image/jpeg"), "taxCard", "t.jpg");
        }
        return f;
    }

    private static ByteArrayContent File(byte[] bytes, string type)
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new MediaTypeHeaderValue(type);
        return c;
    }

    private async Task<string> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    [Fact]
    public async Task Anyone_can_apply_with_a_multipart_form_and_check_the_status_with_their_phone()
    {
        var created = await Client().PostAsync("/public/registrations", Form(_area));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal("pending", body.GetProperty("status").GetString());
        Assert.Equal(3, _files.Files.Count);

        Assert.Equal(HttpStatusCode.OK, (await Client().GetAsync($"/public/registrations/{id}?phone=01001234567")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client().GetAsync($"/public/registrations/{id}?phone=01000000000")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client().GetAsync($"/public/registrations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client().PostAsync("/public/registrations", Form(_area))).StatusCode);
    }

    [Fact]
    public async Task The_registration_form_can_list_the_active_areas_without_signing_in()
    {
        factory.Master.Lists[AxilRep.Application.MasterData.MasterList.Areas].AddRange(
        [
            new(Guid.NewGuid(), "NC", "Nasr City", "مدينة نصر", true, null, null, null),
            new(Guid.NewGuid(), "OLD", "Closed", "مغلقة", false, null, null, null)
        ]);
        var r = await Client().GetAsync("/public/registrations/areas");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var list = await r.Content.ReadFromJsonAsync<JsonElement>();
        var codes = list.EnumerateArray().Select(a => a.GetProperty("code").GetString()).ToList();
        Assert.Contains("NC", codes);
        Assert.DoesNotContain("OLD", codes);
        Assert.False(list[0].TryGetProperty("active", out _));
    }

    [Fact]
    public async Task Bad_uploads_are_refused_with_400_and_nothing_is_stored()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsync("/public/registrations", Form(_area, "01005550001", license: "MZ-an-exe-renamed"u8.ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsync("/public/registrations", Form(_area, "01005550002", withDocs: false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsJsonAsync("/public/registrations", new { phone = "01005550003" })).StatusCode);

        var unknown = Form(_area, "01005550004"); unknown.Add(File(RegistrationServiceTests.Png, "image/png"), "avatar", "a.png");
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsync("/public/registrations", unknown)).StatusCode);

        var tooBig = Form(_area, "01005550005", license: [.. RegistrationServiceTests.Png, .. new byte[6 * 1024 * 1024]]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsync("/public/registrations", tooBig)).StatusCode);
        Assert.Empty(_store.Requests);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task Review_endpoints_need_sign_in_and_the_review_permission()
    {
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/admin/registrations", null)).StatusCode);
        var plain = await SignInAsync("catalog.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/admin/registrations", plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, $"/admin/registrations/{id}", plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, $"/admin/registrations/{id}/documents/{id}", plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/admin/registrations/{id}/accept", plain, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/admin/registrations/{id}/reject", plain, new { reason = "reason reason" })).StatusCode);
    }

    [Fact]
    public async Task A_reviewer_lists_opens_downloads_accepts_and_rejects()
    {
        var reviewer = await SignInAsync("registrations.review");
        var first = (await (await Client().PostAsync("/public/registrations", Form(_area, "01001110001"))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var second = (await (await Client().PostAsync("/public/registrations", Form(_area, "01001110002"))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var list = await (await Send(HttpMethod.Get, "/admin/registrations?status=pending", reviewer)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, list.GetProperty("total").GetInt32());

        var detail = await (await Send(HttpMethod.Get, $"/admin/registrations/{first}", reviewer)).Content.ReadFromJsonAsync<JsonElement>();
        var docs = detail.GetProperty("request").GetProperty("documents");
        Assert.Equal(3, docs.GetArrayLength());
        var pdf = docs.EnumerateArray().First(d => d.GetProperty("kind").GetString() == "commercial_register").GetProperty("id").GetGuid();
        var file = await Send(HttpMethod.Get, $"/admin/registrations/{first}/documents/{pdf}", reviewer);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal(RegistrationServiceTests.Pdf, await file.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/admin/registrations/{second}/documents/{pdf}", reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/admin/registrations/{Guid.NewGuid()}", reviewer)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/admin/registrations/{first}/accept", reviewer, new { newCode = "PH-77" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/admin/registrations/{first}/accept", reviewer, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/admin/registrations/{second}/reject", reviewer, new { reason = "no" })).StatusCode);
        var rejected = await Send(HttpMethod.Post, $"/admin/registrations/{second}/reject", reviewer, new { reason = "License is expired", sendSms = false });
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);

        var status = await (await Client().GetAsync($"/public/registrations/{second}?phone=01001110002")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("rejected", status.GetProperty("status").GetString());
        Assert.Equal("License is expired", status.GetProperty("reason").GetString());
    }
}

public class RegistrationRateLimitTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task The_public_endpoint_answers_429_after_the_hourly_limit()
    {
        var store = new InMemoryRegistrationStore();
        var area = Guid.NewGuid(); store.Areas.Add(area);
        var client = RegistrationApiTests.Build(factory, store, new InMemoryDocumentStorage(), b => b.UseSetting("Registration:RateLimitPerHour", "3"));
        for (var i = 0; i < 3; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostAsync("/public/registrations", RegistrationApiTests.Form(area, $"0100000000{i}"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync("/public/registrations", RegistrationApiTests.Form(area, "01000000009"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync($"/public/registrations/{Guid.NewGuid()}?phone=1")).StatusCode);
    }
}
