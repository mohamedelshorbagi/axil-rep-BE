using AxilRep.Application.Admin;
using AxilRep.Application.Fulfilment;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class FulfilmentServiceTests
{
    private sealed class FakeFulfilment : IFulfilmentStore
    {
        public bool ShortOk { get; set; } = true;
        public DispatchResult Dispatch { get; set; } = new(DispatchOutcome.Dispatched, []);
        public (IReadOnlyDictionary<Guid, int> Accepted, OrderTotals Totals, NewOrder? Pre)? Saved { get; private set; }
        public Task<bool> ShortPickAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals totals, NewOrder? pre, Guid? by, string? reason, CancellationToken ct = default)
        { Saved = (accepted, totals, pre); return Task.FromResult(ShortOk); }
        public Task<DispatchResult> DispatchAsync(Guid orderId, Guid rep, Guid? by, CancellationToken ct = default) => Task.FromResult(Dispatch);
        public Task<IReadOnlyList<DeliveryRep>> ListDeliveryRepsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeliveryRep>>([new DeliveryRep(Guid.Empty, "Rep", null)]);
        public Task<Guid?> GetActiveRepAsync(Guid orderId, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
    }

    private sealed class NoopAudit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) => Task.CompletedTask;
    }

    private readonly InMemoryOrderStore _orders = new();
    private readonly InMemoryInventoryStore _stock = new();
    private readonly FakeFulfilment _f = new();
    private readonly RecordingEvents _events = new();
    private readonly FulfilmentService _svc;
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid(), _by = Guid.NewGuid();

    public FulfilmentServiceTests()
    {
        _svc = new FulfilmentService(_orders, _f, _stock, _events, new NoopAudit());
        _stock.KnownProducts.Add(_a); _stock.KnownProducts.Add(_b);
    }

    private async Task<Guid> OrderAsync(string status, decimal cashPct = 0m, params (Guid P, int Qty)[] lines)
    {
        if (lines.Length == 0) lines = [(_a, 10), (_b, 4)];
        var priced = lines.Select(l => new PricedLine(l.P, "C", "P", "م", l.Qty, 100m, 0m, 100m, l.Qty * 100m, l.Qty * 100m)).ToList();
        var gross = priced.Sum(l => l.LineGross); var cash = PriceEngine.Round(gross * cashPct / 100m);
        var id = Guid.NewGuid(); var pharmacy = new PharmacyRef(Guid.NewGuid(), "Al Amal", null, true);
        _orders.Pharmacies.Add(pharmacy);
        await _orders.PlaceAsync([new NewOrder(id, pharmacy.Id, null, false, null, status, PaymentMethod.Cash, null,
            new PriceBreakdown(priced, gross, 0m, gross, cashPct, cash, 0, 0m, gross - cash, false))]);
        _orders.Accepted[id] = lines.ToDictionary(l => l.P, l => l.Qty);
        return id;
    }

    [Fact]
    public async Task The_service_lists_the_delivery_reps_from_the_store()
    {
        var reps = await _svc.DeliveryRepsAsync();
        Assert.Equal("Rep", Assert.Single(reps).FullName);
    }

    [Fact]
    public async Task The_pick_plan_lists_batches_earliest_expiry_first_without_expired_ones()
    {
        var id = await OrderAsync(OrderStatus.Accepted);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await _stock.ReceiveAsync(_a, "LATE", today.AddDays(300), 8, null, null);
        await _stock.ReceiveAsync(_a, "SOON", today.AddDays(20), 6, null, null);
        await _stock.ReceiveAsync(_a, "OLD", today.AddDays(-3), 50, null, null);
        var plan = (await _svc.GetAsync(id)).Value!;
        var line = plan.Lines.Single(l => l.ProductId == _a);
        Assert.Equal(["SOON", "LATE"], line.Parts.Select(p => p.BatchNo));
        Assert.Equal([6, 4], line.Parts.Select(p => p.Units));
        Assert.True(line.Covered);
        Assert.False(plan.Lines.Single(l => l.ProductId == _b).Covered);   // nothing in stock for it
        Assert.False(plan.CanDispatch);
    }

    [Fact]
    public async Task Only_accepted_orders_start_preparing_and_pressing_twice_is_harmless()
    {
        var accepted = await OrderAsync(OrderStatus.Accepted);
        Assert.True((await _svc.PrepareAsync(accepted, _by)).Succeeded);
        Assert.Equal(OrderStatus.Preparing, (await _orders.GetOrderAsync(accepted))!.Status);
        Assert.True((await _svc.PrepareAsync(accepted, _by)).Succeeded);
        Assert.Single(_events.Published, e => e.To == OrderStatus.Preparing);
        Assert.Equal(AdminError.NotFound, (await _svc.PrepareAsync(await OrderAsync(OrderStatus.Requested), _by)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.PrepareAsync(Guid.NewGuid(), _by)).Error);
    }

    [Fact]
    public async Task A_stale_prepare_is_a_conflict_and_a_failing_notification_is_ignored()
    {
        var id = await OrderAsync(OrderStatus.Accepted);
        _orders.LoseNextTransition = true;
        Assert.Equal(AdminError.Conflict, (await _svc.PrepareAsync(id, _by)).Error);
        var id2 = await OrderAsync(OrderStatus.Accepted);
        _events.Fail = true;
        Assert.True((await _svc.PrepareAsync(id2, _by)).Succeeded);
    }

    [Fact]
    public async Task Sending_less_reprices_the_order_and_builds_the_preorder_for_the_rest()
    {
        var id = await OrderAsync(OrderStatus.Preparing, cashPct: 10m);
        var r = await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, 6)], "short on shelf"), _by);
        Assert.True(r.Succeeded, r.Message);
        var (accepted, totals, pre) = _f.Saved!.Value;
        Assert.Equal(6, accepted[_a]); Assert.Equal(4, accepted[_b]);
        Assert.Equal(1000m, totals.Gross);
        Assert.Equal(900m, totals.Net);                        // 10% cash discount kept
        Assert.Equal(OrderStatus.Preorder, pre!.Status);
        Assert.Equal(id, pre.ParentOrderId);
        Assert.Equal(4, pre.Price.Lines.Single().Qty);
        Assert.Equal(360m, pre.Price.Net);                     // 400 less the same 10%
    }

    [Theory]
    [InlineData(null, 5)]        // no reason
    [InlineData("why", -1)]      // negative
    [InlineData("why", 11)]      // more than accepted
    [InlineData("why", 10)]      // nothing lowered
    public async Task Bad_short_picks_are_refused(string? reason, int qty)
    {
        var id = await OrderAsync(OrderStatus.Preparing);
        var r = await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, qty)], reason), _by);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Null(_f.Saved);
    }

    [Fact]
    public async Task Short_pick_needs_a_preparing_order_a_known_product_and_something_left_to_send()
    {
        var accepted = await OrderAsync(OrderStatus.Accepted);
        Assert.Equal(AdminError.Conflict, (await _svc.ShortPickAsync(accepted, new ShortPickRequest([new PickedLine(_a, 1)], "x"), _by)).Error);
        var id = await OrderAsync(OrderStatus.Preparing);
        Assert.Equal(AdminError.Invalid, (await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(Guid.NewGuid(), 1)], "x"), _by)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, 1), new PickedLine(_a, 2)], "x"), _by)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, 0), new PickedLine(_b, 0)], "x"), _by)).Error);
        _f.ShortOk = false;
        Assert.Equal(AdminError.Conflict, (await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, 1)], "x"), _by)).Error);
    }

    [Fact]
    public async Task A_special_discount_blocks_sending_less()
    {
        var id = await OrderAsync(OrderStatus.Preparing);
        _orders.SpecialAmounts[id] = 50m;
        var r = await _svc.ShortPickAsync(id, new ShortPickRequest([new PickedLine(_a, 1)], "x"), _by);
        Assert.Equal(AdminError.Conflict, r.Error);
        Assert.Contains("special discount", r.Message);
    }

    [Theory]
    [InlineData(DispatchOutcome.WrongStatus, AdminError.Conflict)]
    [InlineData(DispatchOutcome.WrongRep, AdminError.Conflict)]
    [InlineData(DispatchOutcome.NotEnoughStock, AdminError.Conflict)]
    [InlineData(DispatchOutcome.RepNotFound, AdminError.Invalid)]
    public async Task Dispatch_failures_map_to_clear_errors(DispatchOutcome outcome, AdminError error)
    {
        var id = await OrderAsync(OrderStatus.Preparing);
        _f.Dispatch = new DispatchResult(outcome, []);
        Assert.Equal(error, (await _svc.DispatchAsync(id, new DispatchRequest(Guid.NewGuid()), _by)).Error);
        Assert.Empty(_events.Published);
    }

    [Fact]
    public async Task Dispatch_tells_the_pharmacy_once_and_a_repeat_is_silent()
    {
        var id = await OrderAsync(OrderStatus.Preparing);
        Assert.True((await _svc.DispatchAsync(id, new DispatchRequest(Guid.NewGuid()), _by)).Succeeded);
        Assert.Single(_events.Published, e => e.To == OrderStatus.OnTheWay);
        _f.Dispatch = new DispatchResult(DispatchOutcome.AlreadyDispatched, []);
        Assert.True((await _svc.DispatchAsync(id, new DispatchRequest(Guid.NewGuid()), _by)).Succeeded);
        Assert.Single(_events.Published, e => e.To == OrderStatus.OnTheWay);
    }

    [Fact]
    public async Task The_queue_only_shows_warehouse_statuses()
    {
        await OrderAsync(OrderStatus.Accepted); await OrderAsync(OrderStatus.Requested);
        Assert.Single((await _svc.QueueAsync(null, null, null)).Value!.Items);
        Assert.Equal(AdminError.Invalid, (await _svc.QueueAsync(OrderStatus.Requested, null, null)).Error);
    }
}
