using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.SalesAreas;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.SalesAreas;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class InMemorySalesAreaStore : ISalesAreaStore
{
    public Dictionary<Guid, SalesAreaInput> Areas { get; } = [];
    public Dictionary<Guid, Guid?> Pharmacies { get; } = []; // pharmacy -> geographic area
    public Dictionary<Guid, Guid> PharmacySales { get; } = [];
    public Dictionary<Guid, AssignmentUser> Users { get; } = [];
    public List<(Guid Pharmacy, string Role, Guid User, bool Open, string? Reason)> Assignments { get; } = [];
    public List<AuditRecord> Audits { get; } = [];

    private SalesAreaView View(Guid id) { var a = Areas[id]; return new(id, a.Code, a.NameEn, a.NameAr, a.Active, PharmacySales.Count(x => x.Value == id)); }
    public Task<IReadOnlyList<SalesAreaView>> ListAreasAsync(bool includeInactive, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SalesAreaView>>(Areas.Where(a => includeInactive || a.Value.Active).Select(a => View(a.Key)).OrderBy(a => a.Code).ToList());
    public Task<SalesAreaView?> GetAreaAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Areas.ContainsKey(id) ? View(id) : null);
    public Task<Guid?> CreateAreaAsync(SalesAreaInput i, AuditRecord audit, CancellationToken ct = default)
    {
        if (Areas.Values.Any(a => a.Code == i.Code)) return Task.FromResult<Guid?>(null);
        var id = Guid.NewGuid(); Areas[id] = i; Audits.Add(audit); return Task.FromResult<Guid?>(id);
    }
    public Task<bool?> UpdateAreaAsync(Guid id, SalesAreaInput i, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Areas.ContainsKey(id)) return Task.FromResult<bool?>(null);
        if (Areas.Any(a => a.Key != id && a.Value.Code == i.Code)) return Task.FromResult<bool?>(false);
        Areas[id] = i; Audits.Add(audit); return Task.FromResult<bool?>(true);
    }
    public Task<PharmacyScopeRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.TryGetValue(id, out var a) ? new PharmacyScopeRef(id, a) : null);
    public Task<AssignmentUser?> GetUserAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Users.GetValueOrDefault(id));
    private Guid? Open(Guid p, string role) { var x = Assignments.FirstOrDefault(a => a.Pharmacy == p && a.Role == role && a.Open); return x.User == Guid.Empty ? null : x.User; }
    public Task<SalesPharmacyPage> ListPharmaciesAsync(SalesPharmacyQuery q, SalesPharmacyScope scope, CancellationToken ct = default)
    {
        var rows = Pharmacies.Where(p =>
        {
            var t = Open(p.Key, "tele_sales"); var r = Open(p.Key, "sales_rep");
            var visible = scope.OnlyUser is { } u ? t == u || r == u : scope.Areas is null || (p.Value is { } a && scope.Areas.Contains(a));
            return visible && (q.SalesAreaId is null || PharmacySales.GetValueOrDefault(p.Key) == q.SalesAreaId)
                && (q.UserId is null || t == q.UserId || r == q.UserId) && (!q.Unassigned || t is null || r is null);
        }).Select(p => new SalesPharmacyView(p.Key, "P" + p.Key.ToString("N")[..4], "Ph", p.Value, PharmacySales.TryGetValue(p.Key, out var s) ? s : null,
            Open(p.Key, "tele_sales"), null, Open(p.Key, "sales_rep"), null)).ToList();
        return Task.FromResult(new SalesPharmacyPage(rows.Skip(q.Skip).Take(q.Take).ToList(), rows.Count));
    }
    public Task<Guid?> GetPharmacySalesAreaAsync(Guid p, CancellationToken ct = default) => Task.FromResult(PharmacySales.TryGetValue(p, out var s) ? (Guid?)s : null);
    public Task SetPharmacySalesAreaAsync(Guid p, Guid? a, AuditRecord audit, CancellationToken ct = default)
    {
        if (a is null) PharmacySales.Remove(p); else PharmacySales[p] = a.Value;
        Audits.Add(audit); return Task.CompletedTask;
    }
    public Task<IReadOnlyList<PharmacyAssignmentView>> HistoryAsync(Guid p, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PharmacyAssignmentView>>(Assignments.Where(a => a.Pharmacy == p)
            .Select(a => new PharmacyAssignmentView(Guid.NewGuid(), p, a.Role, a.User, "U", DateTimeOffset.UtcNow, null, a.Open ? null : DateTimeOffset.UtcNow, a.Reason)).ToList());
    public Task<Guid?> OpenAssigneeAsync(Guid p, string role, CancellationToken ct = default) => Task.FromResult(Open(p, role));
    public Task<Guid?> ReassignAsync(Guid p, string role, Guid? user, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        var before = Open(p, role);
        for (var i = 0; i < Assignments.Count; i++)
            if (Assignments[i].Pharmacy == p && Assignments[i].Role == role && Assignments[i].Open) Assignments[i] = Assignments[i] with { Open = false, Reason = reason };
        if (user is { } u) Assignments.Add((p, role, u, true, reason));
        Audits.Add(audit); return Task.FromResult(before);
    }
}

public class SalesAreaServiceTests
{
    private readonly InMemorySalesAreaStore _s = new();
    private readonly SalesAreaService _svc;
    private readonly Guid _geo = Guid.NewGuid(), _manager = Guid.NewGuid();
    public SalesAreaServiceTests() => _svc = new SalesAreaService(_s);
    private SalesCaller Manager(params string[] scopes) => new(_manager, true, scopes.Length == 0 ? ["global"] : scopes);
    private Guid Pharmacy(Guid? geo = null) { var id = Guid.NewGuid(); _s.Pharmacies[id] = geo ?? _geo; return id; }
    private Guid User(bool active = true) { var id = Guid.NewGuid(); _s.Users[id] = new(id, "U", active); return id; }

    [Fact]
    public async Task Areas_are_validated_unique_by_code_and_audited()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAreaAsync(new("", "A", "ا"), _manager, null)).Error);
        var a = await _svc.CreateAreaAsync(new(" N1 ", "North", "الشمال"), _manager, "1.1.1.1");
        Assert.Equal("N1", a.Value!.Code);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateAreaAsync(new("N1", "Other", "آخر"), _manager, null)).Error);
        var b = (await _svc.CreateAreaAsync(new("S1", "South", "الجنوب"), _manager, null)).Value!;
        Assert.Equal(AdminError.Conflict, (await _svc.UpdateAreaAsync(b.Id, new("N1", "South", "الجنوب"), _manager, null)).Error);
        Assert.False((await _svc.UpdateAreaAsync(b.Id, new("S1", "South", "الجنوب", false), _manager, null)).Value!.Active);
        Assert.Equal(AdminError.NotFound, (await _svc.UpdateAreaAsync(Guid.NewGuid(), new("Z", "Z", "ز"), _manager, null)).Error);
        Assert.Equal(["sales_area.create", "sales_area.create", "sales_area.update"], _s.Audits.Select(x => x.Action));
        Assert.Single((await _svc.ListAreasAsync(false)).Value!);
        Assert.Equal(2, (await _svc.ListAreasAsync(true)).Value!.Count);
    }

    [Fact]
    public async Task Assigning_moves_the_pharmacy_and_keeps_the_previous_person_as_history()
    {
        var ph = Pharmacy(); var u1 = User(); var u2 = User();
        Assert.True((await _svc.AssignAsync(ph, "tele_sales", new(u1, null), Manager(), null)).Succeeded);
        Assert.True((await _svc.AssignAsync(ph, "tele_sales", new(u1, null), Manager(), null)).Succeeded); // repeat: no change
        Assert.True((await _svc.AssignAsync(ph, "tele_sales", new(u2, " leaving "), Manager(), null)).Succeeded);
        Assert.True((await _svc.AssignAsync(ph, "sales_rep", new(u1, null), Manager(), null)).Succeeded);
        Assert.Equal(u2, await _s.OpenAssigneeAsync(ph, "tele_sales"));
        Assert.Equal(u1, await _s.OpenAssigneeAsync(ph, "sales_rep"));
        var hist = (await _svc.HistoryAsync(ph, Manager())).Value!;
        Assert.Equal(3, hist.Count);
        Assert.Equal(3, _s.Audits.Count); // the repeat wrote nothing

        Assert.True((await _svc.UnassignAsync(ph, "sales_rep", new("gone"), Manager(), null)).Succeeded);
        Assert.Null(await _s.OpenAssigneeAsync(ph, "sales_rep"));
        var before = _s.Audits.Count;
        Assert.True((await _svc.UnassignAsync(ph, "sales_rep", new(null), Manager(), null)).Succeeded);
        Assert.Equal(before, _s.Audits.Count);
    }

    [Fact]
    public async Task Bad_roles_reasons_and_users_are_refused()
    {
        var ph = Pharmacy();
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(ph, "boss", new(User(), null), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(ph, "sales_rep", new(User(), new string('x', 501)), Manager(), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AssignAsync(ph, "sales_rep", new(Guid.NewGuid(), null), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(ph, "sales_rep", new(User(false), null), Manager(), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AssignAsync(Guid.NewGuid(), "sales_rep", new(User(), null), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.UnassignAsync(ph, "boss", new(null), Manager(), null)).Error);
    }

    [Fact]
    public async Task A_manager_outside_the_pharmacys_area_or_a_non_manager_cannot_change_it()
    {
        var other = Guid.NewGuid();
        var ph = Pharmacy(_geo); var u = User();
        Assert.Equal(AdminError.NotFound, (await _svc.AssignAsync(ph, "sales_rep", new(u, null), Manager($"area:{other}"), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AssignAsync(ph, "sales_rep", new(u, null), new SalesCaller(u, false, ["global"]), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.HistoryAsync(ph, Manager($"area:{other}"))).Error);
        Assert.True((await _svc.AssignAsync(ph, "sales_rep", new(u, null), Manager($"area:{_geo}"), null)).Succeeded);
    }

    [Fact]
    public async Task The_sales_area_of_a_pharmacy_is_set_cleared_and_must_be_active()
    {
        var ph = Pharmacy();
        var a = (await _svc.CreateAreaAsync(new("A", "A", "ا"), _manager, null)).Value!;
        var off = (await _svc.CreateAreaAsync(new("B", "B", "ب", false), _manager, null)).Value!;
        Assert.Equal(AdminError.NotFound, (await _svc.SetSalesAreaAsync(ph, Guid.NewGuid(), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SetSalesAreaAsync(ph, off.Id, Manager(), null)).Error);
        Assert.True((await _svc.SetSalesAreaAsync(ph, a.Id, Manager(), null)).Succeeded);
        Assert.Equal(1, (await _s.GetAreaAsync(a.Id))!.PharmacyCount);
        Assert.True((await _svc.SetSalesAreaAsync(ph, null, Manager(), null)).Succeeded);
        Assert.Equal(0, (await _s.GetAreaAsync(a.Id))!.PharmacyCount);
    }

    [Fact]
    public async Task A_rep_sees_only_their_own_pharmacies_whatever_filters_they_send_and_a_manager_only_their_areas()
    {
        var mine = Pharmacy(); var theirs = Pharmacy(); var elsewhere = Pharmacy(Guid.NewGuid());
        var rep = User(); var colleague = User();
        await _svc.AssignAsync(mine, "sales_rep", new(rep, null), Manager(), null);
        await _svc.AssignAsync(theirs, "sales_rep", new(colleague, null), Manager(), null);
        await _svc.AssignAsync(elsewhere, "tele_sales", new(rep, null), Manager(), null);

        var repCaller = new SalesCaller(rep, false, ["global"]);
        var page = (await _svc.ListPharmaciesAsync(new(null, null, colleague, true, 0, 50), repCaller)).Value!;
        Assert.Equal(new[] { mine, elsewhere }.Order(), page.Items.Select(i => i.Id).Order());

        var scoped = (await _svc.ListPharmaciesAsync(new(null, null, null, false, 0, 50), Manager($"area:{_geo}"))).Value!;
        Assert.Equal(new[] { mine, theirs }.Order(), scoped.Items.Select(i => i.Id).Order());
        var unassigned = (await _svc.ListPharmaciesAsync(new(null, null, null, true, 0, 50), Manager())).Value!;
        Assert.Equal(3, unassigned.Total);
        Assert.Single((await _svc.ListPharmaciesAsync(new(null, null, rep, false, 0, 1), Manager())).Value!.Items);
        Assert.Equal(2, (await _svc.ListPharmaciesAsync(new(null, null, rep, false, 0, 50), Manager())).Value!.Total);
    }
}

public class SalesAreaApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemorySalesAreaStore _store = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("orders", "Orders", "الطلبات", true, 1) } };
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<ISalesAreaStore>(); s.AddSingleton<ISalesAreaStore>(_store);
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private async Task<(string Token, Guid Id)> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var id = factory.AddUser(email, "Passw0rd!x", permissions, ["global"]).Id;
        _store.Users[id] = new(id, "U", true);
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return ((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!, id);
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    [Fact]
    public async Task Permissions_are_enforced_and_the_manager_flow_works_end_to_end()
    {
        var ph = Guid.NewGuid(); _store.Pharmacies[ph] = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/sales/pharmacies", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/sales/pharmacies", (await SignInAsync()).Token)).StatusCode);
        var (viewer, viewerId) = await SignInAsync("sales_areas.view");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/sales/pharmacies", viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/sales/areas", viewer, new { code = "A", nameEn = "A", nameAr = "ا" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, $"/sales/pharmacies/{ph}/tele_sales", viewer, new { userId = viewerId })).StatusCode);

        var (manager, _) = await SignInAsync("sales_areas.manage");
        var created = await Send(HttpMethod.Post, "/sales/areas", manager, new { code = "A", nameEn = "A", nameAr = "ا" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var areaId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/sales/areas", manager, new { code = "A", nameEn = "B", nameAr = "ب" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/sales/pharmacies/{ph}/sales-area", manager, new { salesAreaId = areaId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/sales/pharmacies/{ph}/sales_rep", manager, new { userId = viewerId, reason = "new" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"/sales/pharmacies/{ph}/boss", manager, new { userId = viewerId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/sales/pharmacies/{Guid.NewGuid()}/sales_rep", manager, new { userId = viewerId })).StatusCode);

        var mine = await (await Send(HttpMethod.Get, "/sales/pharmacies", viewer)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, mine.GetProperty("total").GetInt32());
        Assert.Equal(1, (await (await Send(HttpMethod.Get, $"/sales/pharmacies/{ph}/assignments", manager)).Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/sales/pharmacies/{ph}/sales_rep?reason=left", manager)).StatusCode);
        var none = await (await Send(HttpMethod.Get, "/sales/pharmacies", viewer)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, none.GetProperty("total").GetInt32());
    }
}

public class EfSalesAreaTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static AuditRecord Audit(string a, string? entity = null) => new(null, a, "pharmacy", entity);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'Sales {Tag()}', '{id:N}@t.com', true)");
        return id;
    }

    private static async Task<Guid> PharmacyAsync(Guid? area = null)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{id}', 'SA{id:N}', 'Ph {Tag()}', {(area is null ? "NULL" : $"'{area}'")})");
        return id;
    }

    [PgFact]
    public async Task Areas_round_trip_codes_are_unique_and_a_pharmacy_moves_between_areas()
    {
        await using var db = NewDb(); var store = new EfSalesAreaStore(db);
        var code = "S" + Tag();
        var id = await store.CreateAreaAsync(new(code, "North", "الشمال", true), new(null, "sales_area.create", "sales_area", null));
        Assert.NotNull(id);
        await using var db2 = NewDb();
        Assert.Null(await new EfSalesAreaStore(db2).CreateAreaAsync(new(code, "Dup", "مكرر", true), new(null, "sales_area.create", "sales_area", null)));
        var other = await new EfSalesAreaStore(db2).CreateAreaAsync(new("S" + Tag(), "South", "الجنوب", true), new(null, "sales_area.create", "sales_area", null));
        Assert.False(await new EfSalesAreaStore(db2).UpdateAreaAsync(other!.Value, new(code, "South", "الجنوب", true), Audit("sales_area.update")));
        Assert.Null(await new EfSalesAreaStore(db2).UpdateAreaAsync(Guid.NewGuid(), new("X" + Tag(), "X", "س", true), Audit("sales_area.update")));

        var ph = await PharmacyAsync();
        await using var db3 = NewDb(); var s3 = new EfSalesAreaStore(db3);
        await s3.SetPharmacySalesAreaAsync(ph, id, Audit("pharmacy.sales_area", ph.ToString()));
        await s3.SetPharmacySalesAreaAsync(ph, other, Audit("pharmacy.sales_area", ph.ToString()));
        Assert.Equal(other, await s3.GetPharmacySalesAreaAsync(ph));
        Assert.Equal(0, (await s3.GetAreaAsync(id!.Value))!.PharmacyCount);
        Assert.Equal(1, (await s3.GetAreaAsync(other!.Value))!.PharmacyCount);
        await s3.SetPharmacySalesAreaAsync(ph, null, Audit("pharmacy.sales_area", ph.ToString()));
        Assert.Null(await s3.GetPharmacySalesAreaAsync(ph));
        Assert.Equal(3, await db3.AuditLog.CountAsync(a => a.Action == "pharmacy.sales_area" && a.EntityId == ph.ToString()));
    }

    [PgFact]
    public async Task Reassigning_ends_the_open_row_keeps_history_and_the_listing_follows_scope()
    {
        var geo = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{geo}', 'G{Tag()}', 'Geo', 'جغرافيا')");
        var ph = await PharmacyAsync(geo); var outside = await PharmacyAsync();
        var u1 = await UserAsync(); var u2 = await UserAsync(); var by = await UserAsync();
        await using var db = NewDb(); var store = new EfSalesAreaStore(db);

        Assert.Null(await store.ReassignAsync(ph, "sales_rep", u1, by, null, Audit("pharmacy.assign")));
        Assert.Equal(u1, await store.ReassignAsync(ph, "sales_rep", u2, by, "moved", Audit("pharmacy.assign")));
        await store.ReassignAsync(ph, "tele_sales", u1, by, null, Audit("pharmacy.assign"));
        await store.ReassignAsync(outside, "sales_rep", u1, by, null, Audit("pharmacy.assign"));
        Assert.Equal(u2, await store.OpenAssigneeAsync(ph, "sales_rep"));
        var hist = await store.HistoryAsync(ph);
        Assert.Equal(3, hist.Count);
        Assert.Single(hist, h => h.Role == "sales_rep" && h.UserId == u1 && h.EndedAt != null && h.Reason == "moved");
        await store.ReassignAsync(ph, "sales_rep", null, by, "gone", Audit("pharmacy.unassign"));
        Assert.Null(await store.OpenAssigneeAsync(ph, "sales_rep"));

        // u1 holds an open row on both pharmacies; the area-scoped manager sees only the one in their area
        var own = await store.ListPharmaciesAsync(new(null, null, null, false, 0, 50), new SalesPharmacyScope([], u1));
        Assert.Equal(new[] { ph, outside }.Order(), own.Items.Select(i => i.Id).Order());
        var scoped = await store.ListPharmaciesAsync(new(null, null, u1, false, 0, 50), new SalesPharmacyScope([geo], null));
        Assert.Equal([ph], scoped.Items.Select(i => i.Id).ToList());
        Assert.Equal(u1, scoped.Items[0].TeleSalesId);
        Assert.Null(scoped.Items[0].SalesRepId);
        var unassigned = await store.ListPharmaciesAsync(new(null, null, null, true, 0, 50), new SalesPharmacyScope([geo], null));
        Assert.Single(unassigned.Items);
        Assert.Empty((await store.ListPharmaciesAsync(new(null, null, null, false, 0, 50), new SalesPharmacyScope([], null))).Items);
    }

    [PgFact]
    public async Task The_database_keeps_one_open_assignment_per_role_and_refuses_history_edits()
    {
        var ph = await PharmacyAsync(); var u = await UserAsync();
        await ExecAsync($"INSERT INTO pharmacy_assignment (pharmacy_id, role, user_id) VALUES ('{ph}', 'sales_rep', '{u}')");
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"INSERT INTO pharmacy_assignment (pharmacy_id, role, user_id) VALUES ('{ph}', 'sales_rep', '{u}')"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"DELETE FROM pharmacy_assignment WHERE pharmacy_id = '{ph}'"));
    }
}
