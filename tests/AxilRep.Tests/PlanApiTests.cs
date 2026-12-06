using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Config;
using AxilRep.Application.Plans;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class PlanApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryPlanStore _store = new();
    private readonly RecordingPlanEvents _events = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("weekly_plans", "Weekly plans", "الخطط الأسبوعية", true, 1) } };
    private readonly Guid _area = Guid.NewGuid();
    private readonly PlanDoctor _doctor = new(Guid.NewGuid(), "Dr A", "A", null, null, null);
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<IPlanStore>(); s.AddSingleton<IPlanStore>(_store);
        s.RemoveAll<IPlanEvents>(); s.AddSingleton<IPlanEvents>(_events);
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

    private async Task<(string Token, Guid Id)> RepAsync()
    {
        var rep = await SignInAsync(["plans.edit"]);
        _store.Doctors[rep.Id] = [_doctor]; _store.RepAreas[rep.Id] = [_area]; _store.RepNames[rep.Id] = "Karim";
        return rep;
    }

    private static object Plan(Guid doctor) => new { days = new[] { new { day = "2026-12-06", dayType = "field", items = new[] { new { time = "10:00", doctorId = doctor } } } } };

    [Fact]
    public async Task Plans_need_sign_in_and_a_plans_permission()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/plans", null)).StatusCode);
        var nobody = (await SignInAsync([])).Token;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/plans", nobody)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/plans/mine/2026-12-06", nobody)).StatusCode);
        var reviewer = (await SignInAsync(["plans.review"])).Token;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/plans", reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/plans/mine/2026-12-06", reviewer, new { days = Array.Empty<object>() })).StatusCode);
        var rep = (await SignInAsync(["plans.edit"])).Token;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/plans/{Guid.NewGuid()}/approve", rep)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/plans/{Guid.NewGuid()}/reject", rep, new { reason = "long enough reason" })).StatusCode);
    }

    [Fact]
    public async Task The_whole_flow_from_draft_to_approval()
    {
        var rep = await RepAsync();
        var manager = (await SignInAsync(["plans.review"])).Token;

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/plans/mine/2026-12-06", rep.Token)).StatusCode);
        var options = await (await Send(HttpMethod.Get, "/plans/mine/options", rep.Token)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Dr A", options.GetProperty("doctors")[0].GetProperty("name").GetString());

        var save = await Send(HttpMethod.Put, "/plans/mine/2026-12-06", rep.Token, Plan(_doctor.Id));
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var plan = await save.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("draft", plan.GetProperty("status").GetString());
        Assert.Equal(1, plan.GetProperty("stats").GetProperty("visits").GetInt32());
        var id = plan.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/plans/mine/2026-12-06/submit", rep.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/plans/mine/2026-12-06/submit", rep.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, "/plans/mine/2026-12-06", rep.Token, Plan(_doctor.Id))).StatusCode);

        var list = await (await Send(HttpMethod.Get, "/plans?status=submitted", manager)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/plans/{id}", manager)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/plans/{id}/options", manager)).StatusCode);

        var approved = await Send(HttpMethod.Post, $"/plans/{id}/approve", manager);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal("approved", (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/plans/{id}/approve", manager)).StatusCode);
        Assert.Equal([(id, true, false)], _events.Sent);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/plans/{id}", rep.Token)).StatusCode);   // the rep reads their own plan by id
    }

    [Fact]
    public async Task A_plan_can_be_sent_back_and_the_reasons_are_checked()
    {
        var rep = await RepAsync();
        var manager = (await SignInAsync(["plans.review"])).Token;
        await Send(HttpMethod.Put, "/plans/mine/2026-12-06", rep.Token, Plan(_doctor.Id));
        var id = (await (await Send(HttpMethod.Post, "/plans/mine/2026-12-06/submit", rep.Token)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/plans/{id}/reject", manager, new { reason = "short" })).StatusCode);
        var r = await Send(HttpMethod.Post, $"/plans/{id}/reject", manager, new { reason = "Please add more class A doctors" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("Please add more class A doctors", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rejectReason").GetString());
    }

    [Fact]
    public async Task Bad_input_is_a_400_and_a_manager_outside_the_area_gets_a_404()
    {
        var rep = await RepAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/plans/mine/2026-12-07", rep.Token, new { days = Array.Empty<object>() })).StatusCode);   // not the first day of the week
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/plans/mine/2026-12-06", rep.Token, Plan(Guid.NewGuid()))).StatusCode);                       // not the rep's doctor
        await Send(HttpMethod.Put, "/plans/mine/2026-12-06", rep.Token, Plan(_doctor.Id));
        var id = (await (await Send(HttpMethod.Post, "/plans/mine/2026-12-06/submit", rep.Token)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var elsewhere = (await SignInAsync(["plans.review"], $"area:{Guid.NewGuid()}")).Token;
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/plans/{id}", elsewhere)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/plans/{id}/approve", elsewhere)).StatusCode);
        var inArea = (await SignInAsync(["plans.review"], $"area:{_area}")).Token;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/plans/{id}", inArea)).StatusCode);
    }

    [Fact]
    public async Task The_plans_routes_disappear_when_the_module_is_off()
    {
        _config.Modules[0] = new ModuleInfo("weekly_plans", "Weekly plans", "الخطط الأسبوعية", false, 1);
        var reviewer = (await SignInAsync(["plans.review"])).Token;
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/plans", reviewer)).StatusCode);
    }
}
