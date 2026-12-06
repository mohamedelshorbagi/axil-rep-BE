using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Config;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Application.Returns;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Returns;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class InMemoryReturnStore(InMemoryOrderStore orders) : IReturnStore
{
    private long _no = 100;
    public Dictionary<Guid, ReturnView> Returns { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public bool LoseNextDecision { get; set; }

    public Task<Guid> CreateAsync(NewReturn r, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid(); var ph = orders.Pharmacies.First(p => p.Id == r.PharmacyId);
        var lines = r.Lines.Select(l =>
        {
            var p = orders.Products.First(x => x.Id == l.ProductId);
            return new ReturnLineView(Guid.NewGuid(), l.ProductId, p.Code, p.NameEn, p.NameAr, l.Quantity, l.ExpiryDate, l.BatchNo, null, null, null, null);
        }).ToList();
        Returns[id] = new(id, ++_no, ph.Id, ph.Name, ph.AreaId, r.OrderId, "submitted", r.Note, DateTimeOffset.UtcNow, null, null, null, null, null, lines);
        Audits.Add(audit); return Task.FromResult(id);
    }
    public Task<ReturnView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Returns.GetValueOrDefault(id));
    public Task<ReturnPage> ListAsync(ReturnQuery q, ReturnFilter f, CancellationToken ct = default)
    {
        var rows = Returns.Values.Where(r => (q.Status is null || r.Status == q.Status)
            && (f.OnlyPharmacy is { } o ? r.PharmacyId == o : f.Areas is null || (r.PharmacyAreaId is { } a && f.Areas.Contains(a))))
            .Select(r => new ReturnSummary(r.Id, r.ReturnNo, r.PharmacyId, r.PharmacyName, r.Status, r.CreatedAt, r.Lines.Count)).ToList();
        return Task.FromResult(new ReturnPage(rows.Skip(q.Skip).Take(q.Take).ToList(), rows.Count));
    }
    public Task<ReturnOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, IReadOnlyList<LineReplacement> reps, Guid? orderId, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Returns.TryGetValue(id, out var r)) return Task.FromResult(ReturnOutcome.NotFound);
        if (LoseNextDecision) { LoseNextDecision = false; return Task.FromResult(ReturnOutcome.WrongStatus); }
        if (r.Status != "submitted") return Task.FromResult(ReturnOutcome.WrongStatus);
        Returns[id] = r with
        {
            Status = approve ? "approved" : "rejected", DecidedBy = by, DecidedAt = DateTimeOffset.UtcNow, RejectReason = reason, ReplacementOrderId = orderId,
            Lines = r.Lines.Select(l => reps.FirstOrDefault(x => x.LineId == l.Id) is { } x ? l with { ReplacementProductId = x.ProductId, ReplacementQuantity = x.Quantity } : l).ToList()
        };
        Audits.Add(audit); return Task.FromResult(ReturnOutcome.Ok);
    }
    public Task<ReturnOutcome> ReceiveAsync(Guid id, Guid by, IReadOnlyList<LineReceipt> lines, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Returns.TryGetValue(id, out var r)) return Task.FromResult(ReturnOutcome.NotFound);
        if (r.Status != "approved") return Task.FromResult(ReturnOutcome.WrongStatus);
        Returns[id] = r with { Status = "received", ReceivedAt = DateTimeOffset.UtcNow, Lines = r.Lines.Select(l => lines.First(x => x.LineId == l.Id) is var x ? l with { ReceivedCondition = x.Condition, ReceivedQuantity = x.Quantity } : l).ToList() };
        Audits.Add(audit); return Task.FromResult(ReturnOutcome.Ok);
    }
}

public class ReturnServiceTests
{
    private readonly InMemoryOrderStore _orders = new();
    private readonly InMemoryInventoryStore _inv = new();
    private readonly InMemoryReturnStore _store;
    private readonly RecordingReservation _reservation = new();
    private readonly RecordingEvents _events = new();
    private readonly ReturnService _svc;
    private readonly Guid _area = Guid.NewGuid();
    private readonly PharmacyRef _ph;
    private readonly ReturnCaller _pharmacist = new(Guid.NewGuid(), false, []);
    private readonly ReturnCaller _desk = new(Guid.NewGuid(), false, ["global"]);
    private readonly Product _a, _b;

    public ReturnServiceTests()
    {
        _store = new InMemoryReturnStore(_orders);
        _svc = new ReturnService(_store, _orders, _reservation, _inv, _events);
        _ph = new PharmacyRef(Guid.NewGuid(), "Al Amal", _area, true, _pharmacist.UserId);
        _orders.Pharmacies.Add(_ph); _orders.PharmacyByUser[_pharmacist.UserId] = _ph.Id;
        _a = Add("A", 200m); _b = Add("B", 100m);
    }

    private Product Add(string code, decimal price)
    {
        var p = new Product(Guid.NewGuid(), code, Guid.NewGuid(), "Item " + code, "صنف " + code, null, null, price, price + 20m, 0m, null, null, null, null, null, null, null, null, AvailabilityOverride.Auto, true);
        _orders.Products.Add(p); _inv.KnownProducts.Add(p.Id); return p;
    }

    private void Stock(Product p, int units) => _inv.Batches.Add(new InMemoryInventoryStore.Batch { ProductId = p.Id, No = "S" + p.Code, Expiry = new DateOnly(2030, 1, 1), Units = units });
    private static ReturnLineInput L(Guid p, int q, DateOnly e, string? b) => new(p, q, e, b);
    private static readonly DateOnly Old = new(2026, 10, 1);
    private SubmitReturnRequest Req(params ReturnLineInput[] lines) => new(null, null, " old stock ", lines);
    private async Task<ReturnView> Submit(params ReturnLineInput[] lines) { var r = await _svc.SubmitAsync(Req(lines), _pharmacist, null); Assert.True(r.Succeeded, r.Message); return r.Value!; }

    [Fact]
    public async Task A_pharmacy_submits_lines_and_bad_input_is_refused()
    {
        var v = await Submit(L(_a.Id, 3, Old, " B1 "), L(_b.Id, 1, Old, null));
        Assert.Equal(("submitted", "old stock", "B1"), (v.Status, v.Note, v.Lines.First(l => l.ProductId == _a.Id).BatchNo));
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(Req(), _pharmacist, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(Req(L(_a.Id, 0, Old, null)), _pharmacist, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, "x"), L(_a.Id, 2, Old, "X")), _pharmacist, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(Req(L(Guid.NewGuid(), 1, Old, null)), _pharmacist, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, null)) with { OrderId = Guid.NewGuid() }, _pharmacist, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, null)), new ReturnCaller(Guid.NewGuid(), false, []), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, null)) with { PharmacyId = Guid.NewGuid() }, _pharmacist, null)).Error);
    }

    [Fact]
    public async Task Staff_return_for_a_pharmacy_only_inside_their_scope()
    {
        var staff = new ReturnCaller(Guid.NewGuid(), true, [$"area:{_area}"]);
        Assert.True((await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, null)) with { PharmacyId = _ph.Id }, staff, null)).Succeeded);
        var outside = new ReturnCaller(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]);
        Assert.Equal(AdminError.Forbidden, (await _svc.SubmitAsync(Req(L(_a.Id, 1, Old, null)) with { PharmacyId = _ph.Id }, outside, null)).Error);
    }

    [Fact]
    public async Task A_pharmacy_sees_only_its_own_returns_and_the_desk_only_its_areas()
    {
        var v = await Submit(L(_a.Id, 1, Old, null));
        var other = new PharmacyRef(Guid.NewGuid(), "Other", Guid.NewGuid(), true, Guid.NewGuid());
        _orders.Pharmacies.Add(other); _orders.PharmacyByUser[other.UserId!.Value] = other.Id;
        var o = new ReturnCaller(other.UserId!.Value, false, []);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(v.Id, o, false)).Error);
        Assert.Empty((await _svc.ListAsync(new(null, null, 0, 10), o, false)).Value!.Items);
        Assert.Single((await _svc.ListAsync(new(null, null, 0, 10), _pharmacist, false)).Value!.Items);
        Assert.Single((await _svc.ListAsync(new(null, null, 0, 10), new ReturnCaller(Guid.NewGuid(), false, [$"area:{_area}"]), true)).Value!.Items);
        Assert.Empty((await _svc.ListAsync(new(null, null, 0, 10), new ReturnCaller(Guid.NewGuid(), false, [$"area:{Guid.NewGuid()}"]), true)).Value!.Items);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(v.Id, new ReturnCaller(Guid.NewGuid(), false, [$"area:{Guid.NewGuid()}"]), true)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(new(null, "odd", 0, 10), _desk, true)).Error);
    }

    [Fact]
    public async Task Approving_creates_a_free_accepted_replacement_order_that_holds_stock_and_tells_the_pharmacy()
    {
        Stock(_a, 10); Stock(_b, 10);
        var v = await Submit(L(_a.Id, 3, Old, "B1"), L(_b.Id, 2, Old, null));
        var la = v.Lines.First(l => l.ProductId == _a.Id); var lb = v.Lines.First(l => l.ProductId == _b.Id);
        var r = await _svc.DecideAsync(v.Id, new(true, null, [new(lb.Id, _a.Id, 1)]), _desk, null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal("approved", r.Value!.Status);
        var order = _orders.Placed.Single();
        Assert.Equal(r.Value.ReplacementOrderId, order.Id);
        Assert.Equal((0m, 0m), (order.Price.Net, order.Price.Subtotal));
        Assert.Equal(600m + 200m, order.Price.Gross);                       // 3 x A (same product, default) + 1 x A (chosen for line B)
        Assert.Equal(1, order.Price.Lines.Count);                           // both lines are product A: one order line of 4
        Assert.Equal(4, order.Price.Lines[0].Qty);
        Assert.Contains($"#{v.ReturnNo}", order.Note);
        Assert.Equal("accepted", _orders.History.Last(h => h.OrderId == order.Id).Row.ToStatus);
        Assert.Equal([(_a.Id, 4)], _reservation.Calls.Single().Lines.Select(l => (l.ProductId, l.Qty)));
        Assert.Contains(_events.Published, e => e.OrderId == order.Id && e.To == "accepted" && e.PharmacyId == _ph.Id);
        Assert.Equal(4, (await _svc.GetAsync(v.Id, _desk, true)).Value!.Lines.Sum(l => l.ReplacementQuantity));
        Assert.Equal(AdminError.Conflict, (await _svc.DecideAsync(v.Id, new(true, null, null), _desk, null)).Error);
    }

    [Fact]
    public async Task A_zero_replacement_quantity_means_no_replacement_and_with_none_no_order_is_made()
    {
        var v = await Submit(L(_a.Id, 3, Old, null));
        var r = await _svc.DecideAsync(v.Id, new(true, null, [new(v.Lines[0].Id, null, 0)]), _desk, null);
        Assert.True(r.Succeeded);
        Assert.Null(r.Value!.ReplacementOrderId);
        Assert.Empty(_orders.Placed);
    }

    [Fact]
    public async Task Not_enough_stock_or_a_bad_choice_leaves_the_return_undecided_and_no_order()
    {
        Stock(_a, 2);
        var v = await Submit(L(_a.Id, 3, Old, null));
        var short1 = await _svc.DecideAsync(v.Id, new(true, null, null), _desk, null);
        Assert.Equal(AdminError.Conflict, short1.Error);
        Assert.Contains("A", short1.Message);
        Assert.Equal("submitted", _store.Returns[v.Id].Status);
        Assert.Empty(_orders.Placed);
        Assert.Equal(AdminError.Invalid, (await _svc.DecideAsync(v.Id, new(true, null, [new(Guid.NewGuid(), null, 1)]), _desk, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.DecideAsync(v.Id, new(true, null, [new(v.Lines[0].Id, Guid.NewGuid(), 1)]), _desk, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.DecideAsync(v.Id, new(true, null, [new(v.Lines[0].Id, null, -1)]), _desk, null)).Error);
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_and_is_final_and_a_desk_outside_the_area_cannot_decide()
    {
        var v = await Submit(L(_a.Id, 1, Old, null));
        Assert.Equal(AdminError.Invalid, (await _svc.DecideAsync(v.Id, new(false, " ", null), _desk, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.DecideAsync(v.Id, new(false, "no", null), new ReturnCaller(Guid.NewGuid(), false, [$"area:{Guid.NewGuid()}"]), null)).Error);
        var r = await _svc.DecideAsync(v.Id, new(false, " not ours ", null), _desk, null);
        Assert.Equal(("rejected", "not ours"), (r.Value!.Status, r.Value.RejectReason));
        Assert.Equal(AdminError.Conflict, (await _svc.DecideAsync(v.Id, new(true, null, null), _desk, null)).Error);
        Assert.Empty(_orders.Placed);
    }

    [Fact]
    public async Task When_someone_else_decides_first_the_replacement_order_is_cancelled_and_its_stock_released()
    {
        Stock(_a, 10);
        var v = await Submit(L(_a.Id, 3, Old, null));
        _store.LoseNextDecision = true;
        var r = await _svc.DecideAsync(v.Id, new(true, null, null), _desk, null);
        Assert.Equal(AdminError.Conflict, r.Error);
        var order = _orders.Placed.Single();
        Assert.Equal("cancelled", _orders.History.Last(h => h.OrderId == order.Id).Row.ToStatus);
        Assert.Equal([order.Id], _reservation.Released);
    }

    [Fact]
    public async Task The_warehouse_receives_sellable_goods_into_stock_and_damaged_goods_only_on_the_return()
    {
        var b = new InMemoryInventoryStore.Batch { ProductId = _a.Id, No = "B1", Expiry = Old, Units = 5 };
        _inv.Batches.Add(b);
        var v = await Submit(L(_a.Id, 3, Old, "B1"), L(_b.Id, 2, Old, null));
        await _svc.DecideAsync(v.Id, new(true, null, [new(v.Lines[0].Id, null, 0), new(v.Lines[1].Id, null, 0)]), _desk, null);
        var la = v.Lines.First(l => l.ProductId == _a.Id); var lb = v.Lines.First(l => l.ProductId == _b.Id);

        Assert.Equal(AdminError.Invalid, (await _svc.ReceiveAsync(v.Id, new([new(la.Id, "sellable", 3)], null), _desk, null)).Error);              // a line missing
        Assert.Equal(AdminError.Invalid, (await _svc.ReceiveAsync(v.Id, new([new(la.Id, "sellable", 4), new(lb.Id, "damaged", 2)], null), _desk, null)).Error); // more than returned
        Assert.Equal(AdminError.Invalid, (await _svc.ReceiveAsync(v.Id, new([new(la.Id, "good", 3), new(lb.Id, "damaged", 2)], null), _desk, null)).Error);
        Assert.Equal(5, b.Units);

        var r = await _svc.ReceiveAsync(v.Id, new([new(la.Id, "sellable", 3), new(lb.Id, "damaged", 2)], null), _desk, null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal("received", r.Value!.Status);
        Assert.Equal(8, b.Units);                                                             // returned into the same batch
        Assert.Single(_inv.Log);                                                              // the damaged line moved nothing
        Assert.Equal((b.Id, MovementType.ReturnIn, 3), (_inv.Log[0].BatchId, _inv.Log[0].Type, _inv.Log[0].Units));
        Assert.Equal(AdminError.Conflict, (await _svc.ReceiveAsync(v.Id, new([new(la.Id, "sellable", 3), new(lb.Id, "damaged", 2)], null), _desk, null)).Error);
    }

    [Fact]
    public async Task A_sellable_line_without_a_known_batch_creates_a_return_batch_and_a_clashing_expiry_stays_apart()
    {
        _inv.Batches.Add(new InMemoryInventoryStore.Batch { ProductId = _b.Id, No = "B7", Expiry = new DateOnly(2031, 1, 1), Units = 1 });
        var v = await Submit(L(_a.Id, 3, Old, null), L(_b.Id, 2, Old, "B7"));
        await _svc.DecideAsync(v.Id, new(true, null, [new(v.Lines[0].Id, null, 0), new(v.Lines[1].Id, null, 0)]), _desk, null);
        var r = await _svc.ReceiveAsync(v.Id, new(v.Lines.Select(l => new ReceiveLine(l.Id, "sellable", l.Quantity)).ToList(), null), _desk, null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Contains(_inv.Batches, x => x.ProductId == _a.Id && x.No == $"RET-{v.ReturnNo}" && x.Units == 3);
        Assert.Contains(_inv.Batches, x => x.ProductId == _b.Id && x.No.StartsWith($"RET-{v.ReturnNo}-") && x.Units == 2);
        Assert.Equal(1, _inv.Batches.Single(x => x.No == "B7").Units);
    }

    [Fact]
    public async Task Only_an_approved_return_can_be_received()
    {
        var v = await Submit(L(_a.Id, 1, Old, null));
        Assert.Equal(AdminError.Conflict, (await _svc.ReceiveAsync(v.Id, new([new(v.Lines[0].Id, "sellable", 1)], null), _desk, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.ReceiveAsync(Guid.NewGuid(), new([], null), _desk, null)).Error);
    }
}

public class ReturnApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryOrderStore _orders = new();
    private readonly InMemoryInventoryStore _inv = new();
    private InMemoryReturnStore? _store;
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("orders", "Orders", "الطلبات", true, 1), new ModuleInfo("warehouse", "Warehouse", "المخزن", true, 2) } };
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        _store = new InMemoryReturnStore(_orders);
        s.RemoveAll<IReturnStore>(); s.AddSingleton<IReturnStore>(_store);
        s.RemoveAll<IOrderStore>(); s.AddSingleton<IOrderStore>(_orders);
        s.RemoveAll<IInventoryStore>(); s.AddSingleton<IInventoryStore>(_inv);
        s.RemoveAll<IStockReservation>(); s.AddSingleton<IStockReservation>(new RecordingReservation());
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

    [Fact]
    public async Task A_return_goes_from_the_pharmacy_through_the_desk_to_the_warehouse()
    {
        var (pharmacist, uid) = await SignInAsync([]);
        var (desk, _) = await SignInAsync(["orders.desk"]);
        var (wh, _) = await SignInAsync(["inventory.manage"]);
        var p = new Product(Guid.NewGuid(), "A", Guid.NewGuid(), "A", "أ", null, null, 100m, 120m, 0m, null, null, null, null, null, null, null, null, AvailabilityOverride.Auto, true);
        _orders.Products.Add(p); _inv.KnownProducts.Add(p.Id);
        var ph = new PharmacyRef(Guid.NewGuid(), "Ph", Guid.NewGuid(), true, uid);
        _orders.Pharmacies.Add(ph); _orders.PharmacyByUser[uid] = ph.Id;
        _ = Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/returns", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/desk/returns", pharmacist)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/warehouse/returns", desk)).StatusCode);
        var created = await Send(HttpMethod.Post, "/returns", pharmacist, new { lines = new[] { new { productId = p.Id, quantity = 2, expiryDate = "2026-10-01", batchNo = "B9" } } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetGuid(); var lineId = body.GetProperty("lines")[0].GetProperty("id").GetGuid();
        Assert.Equal(1, (await (await Send(HttpMethod.Get, "/desk/returns?status=submitted", desk)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/desk/returns/{id}/decision", desk, new { approve = false })).StatusCode);
        var approved = await Send(HttpMethod.Post, $"/desk/returns/{id}/decision", desk, new { approve = true, replacements = new[] { new { lineId, quantity = 0 } } });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/warehouse/returns", wh)).StatusCode);
        var rec = await Send(HttpMethod.Post, $"/warehouse/returns/{id}/receive", wh, new { lines = new[] { new { lineId, condition = "damaged", quantity = 2 } } });
        Assert.Equal("received", (await rec.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal("received", (await (await Send(HttpMethod.Get, $"/returns/{id}", pharmacist)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }
}

public class EfReturnTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static AuditRecord Audit(string a, string? e = null) => new(null, a, "return_request", e);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        return id;
    }

    private static async Task<(Guid Pharmacy, Guid Area)> PharmacyAsync()
    {
        var area = Guid.NewGuid(); var ph = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'R{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{ph}', 'RP{ph:N}', 'Ph {Tag()}', '{area}')");
        return (ph, area);
    }

    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', 'P{Tag()}', '{line}', 'P', 'ص', 10, 12)");
        return p;
    }

    [PgFact]
    public async Task A_return_is_stored_with_lines_decided_once_then_received_with_the_audit_rows()
    {
        var (ph, area) = await PharmacyAsync(); var p1 = await ProductAsync(); var p2 = await ProductAsync(); var user = await UserAsync();
        await using var db = NewDb(); var store = new EfReturnStore(db);
        var id = await store.CreateAsync(new(ph, null, user, "note", [new(p1, 3, new DateOnly(2026, 10, 1), "B1"), new(p2, 1, new DateOnly(2026, 9, 1), null)]), Audit("return.submit"));
        var v = (await store.GetAsync(id))!;
        Assert.Equal(("submitted", area, 2), (v.Status, v.PharmacyAreaId, v.Lines.Count));
        Assert.True(v.ReturnNo > 0);
        Assert.Equal(1, (await store.ListAsync(new(null, "submitted", 0, 10), new([area], null))).Items.Count(i => i.Id == id));
        Assert.DoesNotContain((await store.ListAsync(new(null, null, 0, 50), new([Guid.NewGuid()], null))).Items, i => i.Id == id);
        Assert.Contains((await store.ListAsync(new(null, null, 0, 50), new(null, ph))).Items, i => i.Id == id);

        // receiving a return that is not approved, or deciding with a replacement that breaks the line rules, changes nothing
        Assert.Equal(ReturnOutcome.WrongStatus, await store.ReceiveAsync(id, user, v.Lines.Select(l => new LineReceipt(l.Id, "sellable", 1)).ToList(), Audit("return.receive")));
        var l1 = v.Lines.First(l => l.ProductId == p1);
        Assert.Equal(ReturnOutcome.Ok, await store.DecideAsync(id, true, user, null, [new(l1.Id, p2, 3)], null, Audit("return.approve", id.ToString())));
        Assert.Equal(ReturnOutcome.WrongStatus, await store.DecideAsync(id, false, user, "late", [], null, Audit("return.reject")));
        Assert.Equal(ReturnOutcome.NotFound, await store.DecideAsync(Guid.NewGuid(), true, user, null, [], null, Audit("return.approve")));
        v = (await store.GetAsync(id))!;
        Assert.Equal(("approved", user), (v.Status, v.DecidedBy));
        Assert.Equal((p2, 3), (v.Lines.First(l => l.Id == l1.Id).ReplacementProductId!.Value, v.Lines.First(l => l.Id == l1.Id).ReplacementQuantity!.Value));

        Assert.Equal(ReturnOutcome.Ok, await store.ReceiveAsync(id, user, [new(l1.Id, "sellable", 3), new(v.Lines.First(l => l.ProductId == p2).Id, "damaged", 1)], Audit("return.receive", id.ToString())));
        Assert.Equal(ReturnOutcome.WrongStatus, await store.ReceiveAsync(id, user, [], Audit("return.receive")));
        v = (await store.GetAsync(id))!;
        Assert.Equal("received", v.Status);
        Assert.NotNull(v.ReceivedAt);
        Assert.Equal(["damaged", "sellable"], v.Lines.Select(l => l.ReceivedCondition!).Order());
    }

    [PgFact]
    public async Task A_rejection_keeps_its_reason_and_the_database_refuses_more_than_it_allows()
    {
        var (ph, _) = await PharmacyAsync(); var p = await ProductAsync(); var user = await UserAsync();
        await using var db = NewDb(); var store = new EfReturnStore(db);
        var id = await store.CreateAsync(new(ph, null, user, null, [new(p, 1, new DateOnly(2026, 10, 1), null)]), Audit("return.submit"));
        Assert.Equal(ReturnOutcome.Ok, await store.DecideAsync(id, false, user, "not ours", [], null, Audit("return.reject", id.ToString())));
        Assert.Equal("not ours", (await store.GetAsync(id))!.RejectReason);
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"UPDATE return_request SET status = 'approved' WHERE id = '{id}'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync($"UPDATE return_line SET quantity = 9 WHERE request_id = '{id}'"));
    }
}
