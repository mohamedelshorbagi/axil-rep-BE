using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Doctors;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class DoctorApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryDoctorStore _store = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("doctors", "Doctors", "الأطباء", true, 1) } };
    private readonly Guid _area = Guid.NewGuid();
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        _store.Areas.Add(_area);
        s.RemoveAll<IDoctorStore>(); s.AddSingleton<IDoctorStore>(_store);
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private async Task<(string Token, Guid Id)> SignInAsync(string[] permissions, params string[] scopes)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var id = factory.AddUser(email, "Passw0rd!x", permissions, scopes.Length == 0 ? ["global"] : scopes).Id;
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return ((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!, id);
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    private static object Doctor(string name, Guid? area) => new { fullName = name, areaId = area, isPrescriber = true, visitDays = new[] { 1, 3 }, visitFrom = "10:00", visitTo = "14:00" };

    [Fact]
    public async Task Doctors_need_sign_in_and_a_doctors_permission()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/doctors", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/doctors", (await SignInAsync([])).Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/doctors", (await SignInAsync(["doctors.view"])).Token)).StatusCode);
        var viewer = (await SignInAsync(["doctors.view"])).Token;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/doctors", viewer, Doctor("X", _area))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/reps/" + Guid.NewGuid() + "/areas", viewer)).StatusCode);
    }

    [Fact]
    public async Task A_manager_creates_assigns_and_the_rep_then_sees_only_that_doctor()
    {
        var (manager, _) = await SignInAsync(["doctors.manage"]);
        var (repToken, repId) = await SignInAsync(["doctors.view"]);
        _store.Reps[repId] = new RepRef(repId, "Rep", true);
        var created = await Send(HttpMethod.Post, "/doctors", manager, Doctor("Dr Mine", _area));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var mine = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var other = (await (await Send(HttpMethod.Post, "/doctors", manager, Doctor("Dr Other", _area))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/doctors/{mine}/rep", manager, new { repId })).StatusCode);
        var list = await (await Send(HttpMethod.Get, "/doctors", repToken)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal("Dr Mine", list.GetProperty("items")[0].GetProperty("fullName").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/doctors/{mine}", repToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/doctors/{other}", repToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, $"/doctors/{mine}/rep", repToken, new { repId })).StatusCode);
    }

    [Fact]
    public async Task A_bad_doctor_is_a_400_a_duplicate_code_a_409()
    {
        var (manager, _) = await SignInAsync(["doctors.manage"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/doctors", manager, Doctor("", _area))).StatusCode);
        var withCode = new { fullName = "A", code = "D-1", areaId = _area };
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/doctors", manager, withCode)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/doctors", manager, withCode)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/doctors/{Guid.NewGuid()}", manager)).StatusCode);
    }

    [Fact]
    public async Task A_manager_limited_to_an_area_cannot_see_or_create_in_another()
    {
        var (all, _) = await SignInAsync(["doctors.manage"]);
        var (scoped, _) = await SignInAsync(["doctors.manage"], $"area:{_area}");
        var elsewhere = Guid.NewGuid(); _store.Areas.Add(elsewhere);
        var id = (await (await Send(HttpMethod.Post, "/doctors", all, Doctor("Far", elsewhere))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/doctors/{id}", scoped)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/doctors", scoped, Doctor("New", elsewhere))).StatusCode);
    }

    [Fact]
    public async Task The_endpoints_are_hidden_while_the_doctors_module_is_off()
    {
        var (manager, _) = await SignInAsync(["doctors.manage"]);
        _config.Modules.Clear();
        _config.Modules.Add(new ModuleInfo("doctors", "Doctors", "الأطباء", false, 1));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/doctors", manager)).StatusCode);
    }
}
