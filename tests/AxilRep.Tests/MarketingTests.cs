using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Marketing;
using AxilRep.Infrastructure.Marketing;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AxilRep.Tests;

public class RoiCalculatorTests
{
    [Theory]
    [InlineData(1500, 1000, 0.5)]      // (1500-1000)/1000
    [InlineData(1000, 1000, 0)]        // pays for itself exactly
    [InlineData(250, 1000, -0.75)]     // spent more than it earned
    [InlineData(-200, 1000, -1.2)]     // sales fell
    public void Roi_is_increase_minus_cost_over_cost(double inc, double cost, double expected) =>
        Assert.Equal((decimal)expected, RoiCalculator.Roi((decimal)inc, (decimal)cost));

    [Theory]
    [InlineData(500, 0)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    public void With_zero_cost_the_roi_is_not_computable_not_a_division_by_zero(double inc, double cost) =>
        Assert.Null(RoiCalculator.Roi((decimal)inc, (decimal)cost));

    [Fact]
    public void Roi_is_rounded_to_four_places() => Assert.Equal(-0.6667m, RoiCalculator.Roi(1000m, 3000m));

    [Fact]
    public void The_increase_is_current_minus_the_preceding_equal_period() => Assert.Equal(-30m, RoiCalculator.Increase(70m, 100m));

    [Fact]
    public void The_previous_period_has_the_same_number_of_months_right_before()
    {
        var p = RoiCalculator.Period(new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 1));
        Assert.Equal(new DateOnly(2026, 1, 1), p.PrevFrom);
        Assert.Equal(new DateOnly(2026, 3, 1), p.PrevTo);
        var y = RoiCalculator.Period(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1));
        Assert.Equal(new DateOnly(2025, 12, 1), y.PrevFrom);
        Assert.Equal(y.PrevFrom, y.PrevTo);
        var w = RoiCalculator.Period(new DateOnly(2026, 11, 1), new DateOnly(2027, 2, 1));
        Assert.Equal(new DateOnly(2026, 7, 1), w.PrevFrom);
        Assert.Equal(new DateOnly(2026, 10, 1), w.PrevTo);
    }
}

internal sealed class InMemoryMarketingStore : IMarketingStore
{
    public Dictionary<Guid, DoctorRef> Doctors { get; } = [];
    public Dictionary<Guid, MarketingRequestView> Requests { get; } = [];
    public Dictionary<Guid, List<SpendView>> Spends { get; } = [];
    public Dictionary<string, PharmacyCodeRef> Pharmacies { get; } = [];
    public List<SalesImportRow> Sales { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public RoiData Roi { get; set; } = new([], []);
    public MarketingFilter? LastRoiFilter { get; private set; }

    public Task<DoctorRef?> GetDoctorAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Doctors.GetValueOrDefault(id));
    public Task<Guid> CreateRequestAsync(Guid repId, MarketingRequestInput i, AuditRecord a, CancellationToken ct = default)
    {
        var dup = Requests.Values.FirstOrDefault(r => i.ClientRequestId is not null && r.Id == i.ClientRequestId);
        if (dup is not null) return Task.FromResult(dup.Id);
        var id = i.ClientRequestId ?? Guid.NewGuid();
        var d = Doctors[i.DoctorId];
        Requests[id] = new(id, repId, "Rep", i.DoctorId, "Dr", d.AreaId, i.Activity, i.Details, i.PlannedDate, i.RequestedAmount, "pending", null, null, null, 0, DateTimeOffset.UtcNow);
        Audits.Add(a); return Task.FromResult(id);
    }
    public Task<MarketingRequestView?> GetRequestAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Requests.TryGetValue(id, out var r) ? r with { SpentTotal = Spends.GetValueOrDefault(id)?.Sum(s => s.Amount) ?? 0 } : null);
    public Task<MarketingPage> ListRequestsAsync(MarketingQuery q, MarketingFilter f, CancellationToken ct = default)
    {
        var rows = Requests.Values.Where(r => (q.Status is null || r.Status == q.Status) && (q.RepId is null || r.RepId == q.RepId)
            && (f.OnlyRep is { } o ? r.RepId == o : f.Areas is null || (r.DoctorAreaId is { } a && f.Areas.Contains(a)))).ToList();
        return Task.FromResult(new MarketingPage(rows.Skip(q.Skip).Take(q.Take).ToList(), rows.Count));
    }
    private DecideOutcome Move(Guid id, string status, Guid? by, string? reason, AuditRecord a)
    {
        if (!Requests.TryGetValue(id, out var r)) return DecideOutcome.NotFound;
        if (r.Status != "pending") return DecideOutcome.NotPending;
        Requests[id] = r with { Status = status, DecidedBy = by, RejectReason = reason }; Audits.Add(a); return DecideOutcome.Ok;
    }
    public Task<DecideOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord a, CancellationToken ct = default) => Task.FromResult(Move(id, approve ? "approved" : "rejected", by, reason, a));
    public Task<DecideOutcome> CancelAsync(Guid id, AuditRecord a, CancellationToken ct = default) => Task.FromResult(Move(id, "cancelled", null, null, a));
    public Task<bool> AddSpendAsync(Guid id, SpendInput i, Guid by, AuditRecord a, CancellationToken ct = default)
    {
        if (Requests[id].Status != "approved") return Task.FromResult(false);
        if (!Spends.TryGetValue(id, out var l)) Spends[id] = l = [];
        l.Add(new(Guid.NewGuid(), id, i.Amount, i.SpentOn, i.ReceiptFileId, i.Note, DateTimeOffset.UtcNow)); Audits.Add(a); return Task.FromResult(true);
    }
    public Task<IReadOnlyList<SpendView>> SpendsAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SpendView>>(Spends.GetValueOrDefault(id) ?? []);
    public Task<IReadOnlyDictionary<string, PharmacyCodeRef>> ResolvePharmaciesAsync(IReadOnlyList<string> codes, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, PharmacyCodeRef>>(Pharmacies.Where(p => codes.Contains(p.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(p => p.Key, p => p.Value));
    public Task<int> UpsertSalesAsync(IReadOnlyList<SalesImportRow> rows, Guid by, AuditRecord a, CancellationToken ct = default)
    {
        foreach (var r in rows) { Sales.RemoveAll(s => s.PharmacyId == r.PharmacyId && s.Month == r.Month); Sales.Add(r); }
        Audits.Add(a); return Task.FromResult(rows.Count);
    }
    public Task<RoiData> RoiDataAsync(RoiPeriod p, MarketingFilter f, CancellationToken ct = default) { LastRoiFilter = f; return Task.FromResult(Roi); }
}

public class MarketingServiceTests
{
    private readonly InMemoryMarketingStore _s = new();
    private readonly MarketingService _svc;
    private readonly Guid _rep = Guid.NewGuid(), _mgr = Guid.NewGuid(), _geo = Guid.NewGuid();
    private readonly Guid _doctor = Guid.NewGuid();
    public MarketingServiceTests() { _svc = new(_s); _s.Doctors[_doctor] = new(_doctor, _geo, _rep, true); }
    private MarketingCaller Rep(Guid? id = null) => new(id ?? _rep, false, ["global"]);
    private MarketingCaller Mgr(params string[] scopes) => new(_mgr, true, scopes.Length == 0 ? ["global"] : scopes);
    private MarketingRequestInput Input(decimal amount = 5000, Guid? client = null) => new(_doctor, " Dinner ", null, null, amount, client);
    private async Task<Guid> Approved(decimal amount = 5000)
    {
        var id = (await _svc.CreateAsync(Input(amount), Rep(), null)).Value!.Id;
        await _svc.DecideAsync(id, new(true, null), Mgr(), null); return id;
    }

    [Fact]
    public async Task A_rep_asks_only_for_their_own_doctors_with_a_valid_amount()
    {
        Assert.Equal("Dinner", (await _svc.CreateAsync(Input(), Rep(), null)).Value!.Activity);
        Assert.Equal(AdminError.NotFound, (await _svc.CreateAsync(Input(), Rep(Guid.NewGuid()), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input(0), Rep(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input(10.005m), Rep(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input() with { Activity = "  " }, Rep(), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.CreateAsync(Input() with { DoctorId = Guid.NewGuid() }, Rep(), null)).Error);
    }

    [Fact]
    public async Task A_retry_with_the_same_client_id_is_not_stored_twice()
    {
        var c = Guid.NewGuid();
        var a = (await _svc.CreateAsync(Input(5000, c), Rep(), null)).Value!;
        var b = (await _svc.CreateAsync(Input(5000, c), Rep(), null)).Value!;
        Assert.Equal(a.Id, b.Id);
        Assert.Single(_s.Requests);
        Assert.Single(_s.Audits);
    }

    [Fact]
    public async Task Only_a_manager_in_scope_decides_once_and_a_rejection_needs_a_reason()
    {
        var id = (await _svc.CreateAsync(Input(), Rep(), null)).Value!.Id;
        Assert.Equal(AdminError.Forbidden, (await _svc.DecideAsync(id, new(true, null), Rep(), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.DecideAsync(id, new(true, null), Mgr($"area:{Guid.NewGuid()}"), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.DecideAsync(id, new(false, "  "), Mgr(), null)).Error);
        Assert.Equal("rejected", (await _svc.DecideAsync(id, new(false, " too high "), Mgr($"area:{_geo}"), null)).Value!.Status);
        Assert.Equal("too high", _s.Requests[id].RejectReason);
        Assert.Equal(AdminError.Conflict, (await _svc.DecideAsync(id, new(true, null), Mgr(), null)).Error);
    }

    [Fact]
    public async Task Only_the_asking_rep_cancels_and_only_while_pending()
    {
        var id = (await _svc.CreateAsync(Input(), Rep(), null)).Value!.Id;
        Assert.Equal(AdminError.NotFound, (await _svc.CancelAsync(id, Rep(Guid.NewGuid()), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.CancelAsync(id, Mgr(), null)).Error);
        Assert.Equal("cancelled", (await _svc.CancelAsync(id, Rep(), null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await _svc.CancelAsync(id, Rep(), null)).Error);
    }

    [Fact]
    public async Task Spend_is_recorded_only_on_an_approved_request_by_the_rep_and_totals_up()
    {
        var pending = (await _svc.CreateAsync(Input(), Rep(), null)).Value!.Id;
        var spend = new SpendInput(1200.50m, new DateOnly(2026, 11, 5), null, " receipt later ");
        Assert.Equal(AdminError.Conflict, (await _svc.AddSpendAsync(pending, spend, Rep(), null)).Error);
        var id = await Approved();
        Assert.Equal(AdminError.Forbidden, (await _svc.AddSpendAsync(id, spend, Mgr(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddSpendAsync(id, spend with { Amount = -1 }, Rep(), null)).Error);
        Assert.Equal(1200.50m, (await _svc.AddSpendAsync(id, spend, Rep(), null)).Value!.SpentTotal);
        Assert.Equal(1700.50m, (await _svc.AddSpendAsync(id, spend with { Amount = 500 }, Rep(), null)).Value!.SpentTotal);
        Assert.Equal(2, (await _svc.SpendsAsync(id, Rep())).Value!.Count);
        Assert.Equal("receipt later", _s.Spends[id][0].Note);
    }

    [Fact]
    public async Task A_rep_lists_only_their_requests_and_a_manager_those_of_their_areas()
    {
        await _svc.CreateAsync(Input(), Rep(), null);
        var other = Guid.NewGuid(); _s.Doctors[other] = new(other, Guid.NewGuid(), other, true);
        await _svc.CreateAsync(Input() with { DoctorId = other }, Rep(other), null);
        Assert.Single((await _svc.ListAsync(new(null, null, other, 0, 20), Rep())).Value!.Items); // the repId filter is ignored for a rep
        Assert.Equal(1, (await _svc.ListAsync(new(null, null, null, 0, 20), Mgr($"area:{_geo}"))).Value!.Total);
        Assert.Equal(2, (await _svc.ListAsync(new(null, null, null, 0, 20), Mgr())).Value!.Total);
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(new("odd", null, null, 0, 20), Mgr())).Error);
    }

    [Fact]
    public async Task The_sales_upload_is_validated_row_by_row_and_saved_only_when_all_rows_are_valid()
    {
        var p1 = Guid.NewGuid(); var p2 = Guid.NewGuid(); var far = Guid.NewGuid();
        _s.Pharmacies["P1"] = new(p1, _geo); _s.Pharmacies["P2"] = new(p2, _geo); _s.Pharmacies["FAR"] = new(far, Guid.NewGuid());
        var bad = new List<SalesUploadRow> { new("P1", "2026-10", 100), new("p1", "2026-10", 5), new("P2", "2026-13", 1), new("NOPE", "2026-10", 1), new("P2", "2026-10", -1), new("P2", "2026-10-15", 1), new(null, "2026-10", 1), new("FAR", "2026-10", 1) };
        var pv = (await _svc.PreviewSalesAsync(bad, Mgr($"area:{_geo}"))).Value!;
        Assert.Equal(1, pv.Valid);
        Assert.Equal(7, pv.Invalid);
        Assert.Contains("twice", pv.Rows[1].Error);
        Assert.Equal(AdminError.Invalid, (await _svc.ImportSalesAsync(bad, Mgr($"area:{_geo}"), null)).Error);
        Assert.Empty(_s.Sales);

        var good = new List<SalesUploadRow> { new("P1", "2026-10", 100), new("P2", "2026-10-01", 250.5m) };
        Assert.Equal(2, (await _svc.ImportSalesAsync(good, Mgr(), null)).Value);
        Assert.Equal(1, (await _svc.ImportSalesAsync([new("P1", "2026-10", 300)], Mgr(), null)).Value);   // re-upload replaces
        Assert.Equal(300, _s.Sales.Single(x => x.PharmacyId == p1).Amount);
        Assert.Equal(AdminError.Forbidden, (await _svc.PreviewSalesAsync(good, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.PreviewSalesAsync([], Mgr())).Error);
    }

    [Fact]
    public async Task The_report_counts_a_pharmacy_once_per_rep_and_once_in_the_total_and_gives_null_roi_without_cost()
    {
        var r1 = Guid.NewGuid(); var r2 = Guid.NewGuid(); var d1 = Guid.NewGuid(); var d2 = Guid.NewGuid(); var d3 = Guid.NewGuid();
        var shared = Guid.NewGuid(); var only = Guid.NewGuid();
        _s.Roi = new RoiData(
            [new(d1, "A", r1, "R1", 1000, 800, 600), new(d2, "B", r1, "R1", 0, 800, 600), new(d3, "C", r2, "R2", 400, 800, 600)],
            [new(r1, "R1", shared, 800, 600), new(r1, "R1", only, 200, 100), new(r2, "R2", shared, 800, 600)]);
        var rep = (await _svc.RoiAsync("2026-07", "2026-09", null, Mgr($"area:{_geo}"))).Value!;
        Assert.Equal("2026-04", rep.PreviousFrom);
        Assert.Equal("2026-06", rep.PreviousTo);
        Assert.Equal([_geo], _s.LastRoiFilter!.Areas);
        Assert.Equal(-0.8m, rep.Doctors.Single(x => x.Name == "A").Roi);          // increase 200, cost 1000
        var r1Line = rep.Reps.Single(x => x.Name == "R1");
        Assert.Equal((1000m, 1000m, 700m, 300m), (r1Line.Cost, r1Line.CurrentSales, r1Line.PreviousSales, r1Line.Increase));
        Assert.Equal(-0.7m, r1Line.Roi);
        Assert.Null(rep.Doctors.Single(x => x.Name == "B").Roi);
        Assert.Equal((1400m, 1000m, 700m), (rep.Total.Cost, rep.Total.CurrentSales, rep.Total.PreviousSales));
        Assert.Equal(AdminError.Forbidden, (await _svc.RoiAsync("2026-07", "2026-09", null, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RoiAsync("2026-09", "2026-07", null, Mgr())).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RoiAsync("2020-01", "2026-09", null, Mgr())).Error);
    }
}

public class MarketingApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryMarketingStore _store = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("marketing", "Marketing", "التسويق", true, 1) } };
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<IMarketingStore>(); s.AddSingleton<IMarketingStore>(_store);
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private async Task<(string Token, Guid Id)> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var id = factory.AddUser(email, "Passw0rd!x", permissions, ["global"]).Id;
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
    public async Task Request_approve_spend_and_report_work_end_to_end_with_the_right_permissions()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/marketing/requests", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/marketing/requests", (await SignInAsync()).Token)).StatusCode);
        var (rep, repId) = await SignInAsync("marketing.request");
        var (mgr, _) = await SignInAsync("marketing.manage");
        var doctor = Guid.NewGuid(); _store.Doctors[doctor] = new(doctor, Guid.NewGuid(), repId, true);

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/marketing/requests", mgr, new { doctorId = doctor, activity = "x", requestedAmount = 10 })).StatusCode);
        var created = await Send(HttpMethod.Post, "/marketing/requests", rep, new { doctorId = doctor, activity = "Dinner", requestedAmount = 2500 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/marketing/requests/{id}/decision", rep, new { approve = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/marketing/requests/{id}/spend", rep, new { amount = 100, spentOn = "2026-11-02" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/marketing/requests/{id}/decision", mgr, new { approve = false })).StatusCode);
        var approved = await (await Send(HttpMethod.Post, $"/marketing/requests/{id}/decision", mgr, new { approve = true })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("approved", approved.GetProperty("status").GetString());
        var spent = await (await Send(HttpMethod.Post, $"/marketing/requests/{id}/spend", rep, new { amount = 1800.25, spentOn = "2026-11-02", note = "venue" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1800.25m, spent.GetProperty("spentTotal").GetDecimal());
        Assert.Equal(1, (await (await Send(HttpMethod.Get, $"/marketing/requests/{id}/spend", rep)).Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/marketing/requests/{id}", (await SignInAsync("marketing.request")).Token)).StatusCode);

        _store.Pharmacies["P1"] = new(Guid.NewGuid(), null);
        var up = await Send(HttpMethod.Post, "/marketing/sales/preview", mgr, new[] { new { pharmacyCode = "P1", month = "2026-10", amount = 10 }, new { pharmacyCode = "X", month = "2026-10", amount = 1 } });
        Assert.Equal(1, (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("invalid").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/marketing/sales", mgr, new[] { new { pharmacyCode = "X", month = "2026-10", amount = 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/marketing/sales", mgr, new[] { new { pharmacyCode = "P1", month = "2026-10", amount = 10 } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/marketing/sales", rep, new[] { new { pharmacyCode = "P1", month = "2026-10", amount = 10 } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/marketing/roi?from=2026-10&to=2026-11", mgr)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/marketing/roi?from=oops&to=2026-11", mgr)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/marketing/roi?from=2026-10&to=2026-11", rep)).StatusCode);
    }
}

public class EfMarketingTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static AuditRecord Audit(string a, string? e = null) => new(null, a, "marketing_request", e);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'Rep {Tag()}', '{id:N}@t.com', true)");
        return id;
    }

    private static async Task<Guid> PharmacyAsync(string code)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name) VALUES ('{id}', '{code}', 'Ph {Tag()}')");
        return id;
    }

    private static async Task<(Guid Doctor, Guid Rep)> DoctorAsync(Guid area, params Guid[] pharmacies)
    {
        var rep = await UserAsync(); var d = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, area_id) VALUES ('{d}', 'Dr {Tag()}', '{area}')");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d}', '{rep}')");
        foreach (var p in pharmacies) await ExecAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{d}', '{p}')");
        return (d, rep);
    }

    private static async Task<Guid> AreaAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{id}', 'M{Tag()}', 'Area', 'منطقة')");
        return id;
    }

    [PgFact]
    public async Task A_request_is_stored_once_per_client_id_decided_once_and_spend_needs_approval()
    {
        var area = await AreaAsync(); var (doc, rep) = await DoctorAsync(area);
        await using var db = NewDb(); var store = new EfMarketingStore(db);
        var client = Guid.NewGuid();
        var input = new MarketingRequestInput(doc, "Dinner", "details", new DateOnly(2026, 12, 20), 3000m, client);
        var id = await store.CreateRequestAsync(rep, input, Audit("marketing.request"));
        await using var db2 = NewDb(); var s2 = new EfMarketingStore(db2);
        Assert.Equal(id, await s2.CreateRequestAsync(rep, input, Audit("marketing.request")));
        Assert.Equal(1, (await s2.ListRequestsAsync(new(null, doc, null, 0, 10), new(null, null))).Total);
        var view = (await s2.GetRequestAsync(id))!;
        Assert.Equal((rep, "pending", 3000m, area), (view.RepId, view.Status, view.RequestedAmount, view.DoctorAreaId));

        Assert.False(await s2.AddSpendAsync(id, new(100, new DateOnly(2026, 12, 21), null, null), rep, Audit("marketing.spend")));   // not approved yet
        Assert.Equal(DecideOutcome.Ok, await s2.DecideAsync(id, true, rep, null, Audit("marketing.approve", id.ToString())));
        Assert.Equal(DecideOutcome.NotPending, await s2.DecideAsync(id, false, rep, "late", Audit("marketing.reject")));
        Assert.Equal(DecideOutcome.NotPending, await s2.CancelAsync(id, Audit("marketing.cancel")));
        Assert.Equal(DecideOutcome.NotFound, await s2.CancelAsync(Guid.NewGuid(), Audit("marketing.cancel")));
        Assert.True(await s2.AddSpendAsync(id, new(1200.5m, new DateOnly(2026, 12, 21), null, "venue"), rep, Audit("marketing.spend")));
        Assert.True(await s2.AddSpendAsync(id, new(300m, new DateOnly(2026, 12, 22), null, null), rep, Audit("marketing.spend")));
        Assert.Equal(1500.5m, (await s2.GetRequestAsync(id))!.SpentTotal);
        Assert.Equal(2, (await s2.SpendsAsync(id)).Count);
        // a rep sees only their own, a manager only the areas in scope
        Assert.Equal(1, (await s2.ListRequestsAsync(new(null, null, null, 0, 10), new(rep, null))).Total);
        Assert.Equal(0, (await s2.ListRequestsAsync(new(null, null, null, 0, 10), new(null, [Guid.NewGuid()]))).Total);
        Assert.Equal(1, (await s2.ListRequestsAsync(new("approved", null, null, 0, 10), new(null, [area]))).Total);
    }

    [PgFact]
    public async Task Sales_upload_replaces_a_month_and_the_roi_counts_a_shared_pharmacy_once()
    {
        var area = await AreaAsync();
        var code1 = "R" + Tag(); var code2 = "R" + Tag();
        var shared = await PharmacyAsync(code1); var solo = await PharmacyAsync(code2);
        // two doctors of one rep, both linked to the shared pharmacy; one also linked to a pharmacy of their own
        var (d1, rep) = await DoctorAsync(area, shared, solo);
        var d2 = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, area_id) VALUES ('{d2}', 'Dr {Tag()}', '{area}')");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d2}', '{rep}')");
        await ExecAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{d2}', '{shared}')");
        await using var db = NewDb(); var store = new EfMarketingStore(db);
        foreach (var d in new[] { d1, d2 })
        {
            var rid = await store.CreateRequestAsync(rep, new(d, "Congress", null, null, 1000m, null), Audit("marketing.request"));
            await store.DecideAsync(rid, true, rep, null, Audit("marketing.approve"));
            await store.AddSpendAsync(rid, new(d == d1 ? 1000m : 0.01m, new DateOnly(2026, 11, 10), null, null), rep, Audit("marketing.spend"));
        }

        var resolved = await store.ResolvePharmaciesAsync([code1.ToLowerInvariant(), "nope"]);
        Assert.Equal(shared, resolved[code1].Id);
        Assert.Single(resolved);
        Assert.Equal(4, await store.UpsertSalesAsync([new(shared, new DateOnly(2026, 10, 1), 500m), new(solo, new DateOnly(2026, 10, 1), 300m),
            new(shared, new DateOnly(2026, 11, 1), 900m), new(solo, new DateOnly(2026, 11, 1), 400m)], rep, new(null, "marketing.sales_upload", "linked_pharmacy_sales", null)));
        await store.UpsertSalesAsync([new(shared, new DateOnly(2026, 11, 1), 1000m)], rep, new(null, "marketing.sales_upload", "linked_pharmacy_sales", null));   // replaces

        var data = await store.RoiDataAsync(RoiCalculator.Period(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1)), new(null, [area]));
        Assert.Equal(2, data.Doctors.Count);
        var a = data.Doctors.Single(x => x.DoctorId == d1); var b = data.Doctors.Single(x => x.DoctorId == d2);
        Assert.Equal((1000m, 1400m, 800m), (a.Cost, a.CurrentSales, a.PreviousSales));    // shared 1000 + solo 400 ; 500 + 300
        Assert.Equal((0.01m, 1000m, 500m), (b.Cost, b.CurrentSales, b.PreviousSales));
        Assert.Equal(2, data.Pharmacies.Count);                                            // the shared pharmacy appears once for the rep
        Assert.Equal(1400m, data.Pharmacies.Sum(x => x.CurrentSales));
        Assert.Empty((await store.RoiDataAsync(RoiCalculator.Period(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1)), new(null, [Guid.NewGuid()]))).Doctors);
        Assert.Equal(2, (await store.RoiDataAsync(RoiCalculator.Period(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1)), new(rep, null))).Doctors.Count);
        // the month 2026-10 earlier than the period start is not part of the current period
        var oct = await store.RoiDataAsync(RoiCalculator.Period(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1)), new(null, [area]));
        Assert.Equal(0m, oct.Doctors.Single(x => x.DoctorId == d1).Cost);
    }

    [PgFact]
    public async Task The_database_refuses_a_negative_sales_amount_and_a_non_month_start()
    {
        var ph = await PharmacyAsync("N" + Tag());
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"INSERT INTO linked_pharmacy_sales (pharmacy_id, month, amount) VALUES ('{ph}', '2026-10-01', -1)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"INSERT INTO linked_pharmacy_sales (pharmacy_id, month, amount) VALUES ('{ph}', '2026-10-05', 1)"));
    }
}
