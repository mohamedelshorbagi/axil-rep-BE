using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class SpecialDiscountServiceTests
{
    private readonly InMemoryOrderStore _store = new();
    private readonly InMemoryPricingStore _pricing = new();
    private readonly RecordingReservation _reservation = new();
    private readonly RecordingEvents _orderEvents = new();
    private readonly RecordingSpecialDiscountEvents _events = new();
    private readonly OrderService _orders;
    private readonly SpecialDiscountService _svc;
    private readonly Guid _area = Guid.NewGuid();
    private readonly PharmacyRef _pharmacy;
    private readonly OrderCaller _pharmacist = new(Guid.NewGuid(), false, []);
    private readonly DeskCaller _manager = new(Guid.NewGuid(), ["global"]);
    private readonly Product _a;

    public SpecialDiscountServiceTests()
    {
        _orders = new OrderService(_store, new PricingService(_pricing), new FakeStock(), _reservation, new FakePoints(), _orderEvents);
        _svc = new SpecialDiscountService(_store, _store, new PricingService(_pricing), _orderEvents, _events);
        _pharmacy = new PharmacyRef(Guid.NewGuid(), "Al Amal", _area, true, _pharmacist.UserId);
        _store.Pharmacies.Add(_pharmacy);
        _store.PharmacyByUser[_pharmacist.UserId] = _pharmacy.Id;
        _a = new Product(Guid.NewGuid(), "A", Guid.NewGuid(), "Item A", "صنف", null, null, 200m, 220m, 10m, null, null, null, null, null, null, null, null, AvailabilityOverride.Auto, true);
        _store.Products.Add(_a);
    }

    /// <summary>40 x 180 = 7200 subtotal, cash 2% = 144, net 7056: above the 5000 threshold.</summary>
    private async Task<Order> BigOrderAsync(string pay = PaymentMethod.Cash, int qty = 40)
    {
        var r = await _orders.PlaceAsync(new PlaceOrderRequest(null, pay, [new(_a.Id, qty)]), _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        return r.Value![0];
    }

    private void SetThreshold(decimal v)
    {
        var i = _pricing.Rules.FindIndex(r => r.Key == PricingService.SpecialDiscountThresholdEgp);
        _pricing.Rules[i] = _pricing.Rules[i] with { Value = v };
    }

    private void SetStatus(Guid id, string status)
    {
        var i = _store.Placed.FindIndex(o => o.Id == id);
        _store.Placed[i] = _store.Placed[i] with { Status = status };
    }

    private async Task<Order> AwaitingAsync(string? note = null)
    {
        var order = await BigOrderAsync();
        Assert.True((await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(note), _pharmacist)).Succeeded);
        return order;
    }

    private static DecideSpecialDiscountRequest Approve(string kind, decimal value) => new(kind, value, null);

    // ---------- asking ----------

    [Fact]
    public async Task A_pharmacy_asks_with_a_note_and_the_order_waits_in_awaiting()
    {
        var order = await BigOrderAsync();
        var r = await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest("  loyal customer "), _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(("loyal customer", SpecialDiscountStatus.Pending, false), (r.Value!.Request!.Note, r.Value.Request.Status, r.Value.CanAsk));
        Assert.Equal(OrderStatus.Awaiting, _store.Placed.Single().Status);
        Assert.Equal(["requested", "awaiting"], (await _orders.TimelineAsync(order.Id, _pharmacist)).Value!.Select(t => t.ToStatus));
        Assert.Equal(5000m, r.Value.Threshold);
    }

    [Fact]
    public async Task The_note_is_optional_and_limited()
    {
        var order = await BigOrderAsync();
        Assert.Equal(AdminError.Invalid, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(new string('x', 501)), _pharmacist)).Error);
        Assert.Equal(OrderStatus.Requested, _store.Placed.Single().Status);
        var r = await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest("   "), _pharmacist);
        Assert.True(r.Succeeded);
        Assert.Null(r.Value!.Request!.Note);
    }

    [Fact]
    public async Task Only_orders_above_the_threshold_can_ask()
    {
        var small = await BigOrderAsync(qty: 10);   // 1764
        var r = await _svc.AskAsync(small.Id, new AskSpecialDiscountRequest(null), _pharmacist);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Contains("5000", r.Message);
        Assert.False((await _svc.StatusAsync(small.Id, _pharmacist)).Value!.CanAsk);
        Assert.Equal(OrderStatus.Requested, _store.Placed.Single().Status);
    }

    [Fact]
    public async Task The_threshold_is_the_company_setting_and_an_exact_threshold_total_cannot_ask()
    {
        var order = await BigOrderAsync();   // 7056
        SetThreshold(7056m);
        Assert.Equal(AdminError.Invalid, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist)).Error);
        SetThreshold(7055.99m);
        Assert.True((await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist)).Succeeded);
    }

    [Fact]
    public async Task One_request_per_order_ever()
    {
        var order = await AwaitingAsync();
        Assert.Equal(AdminError.Conflict, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist)).Error);
        await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, "no"), _manager);
        // rejected and back to requested, but it can never be asked again
        var again = await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist);
        Assert.Equal(AdminError.Conflict, again.Error);
        Assert.False((await _svc.StatusAsync(order.Id, _pharmacist)).Value!.CanAsk);
    }

    [Theory]
    [InlineData("preorder")]
    [InlineData("awaiting")]
    [InlineData("accepted")]
    [InlineData("preparing")]
    [InlineData("ontheway")]
    [InlineData("delivered")]
    [InlineData("cancelled")]
    [InlineData("rejected")]
    public async Task Asking_is_only_possible_before_the_order_is_accepted(string status)
    {
        var order = await BigOrderAsync();
        SetStatus(order.Id, status);
        Assert.Equal(AdminError.Conflict, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist)).Error);
        Assert.Empty(_store.Requests);
    }

    [Fact]
    public async Task Another_pharmacy_cannot_ask_or_look_but_an_in_scope_rep_with_the_permission_can()
    {
        var order = await BigOrderAsync();
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true, Guid.NewGuid());
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        Assert.Equal(AdminError.NotFound, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), stranger)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.StatusAsync(order.Id, stranger)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), new OrderCaller(Guid.NewGuid(), false, ["global"]))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), new OrderCaller(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.StatusAsync(Guid.NewGuid(), _pharmacist)).Error);
        Assert.True((await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), new OrderCaller(Guid.NewGuid(), true, [$"area:{_area}"]))).Succeeded);
    }

    [Fact]
    public async Task If_the_order_moved_while_asking_it_is_a_conflict()
    {
        var order = await BigOrderAsync();
        SetStatus(order.Id, OrderStatus.Cancelled);
        // the read inside the service sees cancelled and refuses before saving anything
        Assert.Equal(AdminError.Conflict, (await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist)).Error);
        Assert.Empty(_store.Requests);
    }

    // ---------- approving ----------

    [Fact]
    public async Task Approving_with_a_percent_takes_it_off_after_the_cash_discount_and_returns_the_order_to_requested()
    {
        var order = await AwaitingAsync();
        var r = await _svc.ApproveAsync(order.Id, Approve("percent", 10), _manager);
        Assert.True(r.Succeeded, r.Message);
        // 7200 - 144 cash = 7056; 10% = 705.60; net 6350.40
        Assert.Equal((705.60m, 6350.40m, OrderStatus.Requested), (r.Value!.Request.Amount!.Value, r.Value.Order.Net, r.Value.Order.Status));
        Assert.Equal(705.60m, r.Value.Order.SpecialDiscount);
        Assert.Equal((SpecialDiscountStatus.Approved, "percent", 10m), (r.Value.Request.Status, r.Value.Request.DecisionKind, r.Value.Request.DecisionValue));
        Assert.Equal(["requested", "awaiting", "requested"], (await _orders.TimelineAsync(order.Id, _pharmacist)).Value!.Select(t => t.ToStatus));
        var decided = Assert.Single(_events.Decided);
        Assert.True(decided.Approved);
        Assert.Equal(6350.40m, decided.Order.Net);
    }

    [Fact]
    public async Task Approving_with_an_egp_value_takes_exactly_that_amount()
    {
        var order = await AwaitingAsync();
        var r = await _svc.ApproveAsync(order.Id, Approve("egp", 500m), _manager);
        Assert.Equal((500m, 6556m), (r.Value!.Order.SpecialDiscount, r.Value.Order.Net));
    }

    [Fact]
    public async Task The_percent_amount_is_rounded_half_away_from_zero()
    {
        var order = await AwaitingAsync();   // base 7056
        var r = await _svc.ApproveAsync(order.Id, Approve("percent", 0.01m), _manager);   // 0.7056 -> 0.71
        Assert.Equal(0.71m, r.Value!.Order.SpecialDiscount);
        Assert.Equal(7055.29m, r.Value.Order.Net);
    }

    [Fact]
    public async Task A_credit_order_has_no_cash_discount_to_take_off_first()
    {
        var order = await BigOrderAsync(PaymentMethod.Credit);   // 7200
        await _svc.AskAsync(order.Id, new AskSpecialDiscountRequest(null), _pharmacist);
        var r = await _svc.ApproveAsync(order.Id, Approve("percent", 5), _manager);
        Assert.Equal((360m, 6840m), (r.Value!.Order.SpecialDiscount, r.Value.Order.Net));
    }

    [Fact]
    public async Task There_is_no_cap_below_the_order_total()
    {
        var order = await AwaitingAsync();
        var full = await _svc.ApproveAsync(order.Id, Approve("percent", 100), _manager);
        Assert.Equal((7056m, 0m), (full.Value!.Order.SpecialDiscount, full.Value.Order.Net));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("voucher", 5)]
    [InlineData("percent", 0)]
    [InlineData("percent", -5)]
    [InlineData("percent", 100.01)]
    [InlineData("egp", 0)]
    [InlineData("egp", 7056.01)]    // more than the order total
    [InlineData("egp", 10.005)]     // more than two decimals
    public async Task Bad_values_are_refused_and_the_order_keeps_waiting(string? kind, double value)
    {
        var order = await AwaitingAsync();
        var r = await _svc.ApproveAsync(order.Id, new DecideSpecialDiscountRequest(kind, (decimal)value, null), _manager);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Equal(OrderStatus.Awaiting, _store.Placed.Single().Status);
        Assert.Equal(SpecialDiscountStatus.Pending, _store.Requests[order.Id].Status);
        Assert.Empty(_events.Decided);
    }

    [Fact]
    public async Task A_missing_value_is_refused()
    {
        var order = await AwaitingAsync();
        Assert.Equal(AdminError.Invalid, (await _svc.ApproveAsync(order.Id, new DecideSpecialDiscountRequest("percent", null, null), _manager)).Error);
    }

    [Fact]
    public async Task A_discount_that_with_the_points_exceeds_the_total_is_refused()
    {
        var order = await AwaitingAsync();
        var i = _store.Placed.FindIndex(o => o.Id == order.Id);
        _store.Placed[i] = _store.Placed[i] with { Price = _store.Placed[i].Price with { PointsUsed = 100, PointsValue = 10m } };
        var r = await _svc.ApproveAsync(order.Id, Approve("percent", 100), _manager);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Contains("points", r.Message);
        Assert.Equal(OrderStatus.Awaiting, _store.Placed[i].Status);
    }

    // ---------- rejecting ----------

    [Fact]
    public async Task Rejecting_needs_a_reason_and_leaves_the_order_unchanged_but_back_to_requested()
    {
        var order = await AwaitingAsync();
        Assert.Equal(AdminError.Invalid, (await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, "  "), _manager)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, new string('x', 501)), _manager)).Error);
        Assert.Equal(OrderStatus.Awaiting, _store.Placed.Single().Status);

        var r = await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, " margin too low "), _manager);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal((SpecialDiscountStatus.Rejected, "margin too low"), (r.Value!.Request.Status, r.Value.Request.RejectReason));
        Assert.Equal((OrderStatus.Requested, 7056m, 0m), (r.Value.Order.Status, r.Value.Order.Net, r.Value.Order.SpecialDiscount));
        Assert.False(Assert.Single(_events.Decided).Approved);
        var timeline = (await _orders.TimelineAsync(order.Id, _pharmacist)).Value!;
        Assert.Contains("margin too low", timeline.Last().Reason);
    }

    // ---------- who and when ----------

    [Fact]
    public async Task A_decision_is_final_and_the_order_must_still_be_awaiting()
    {
        var order = await AwaitingAsync();
        await _svc.ApproveAsync(order.Id, Approve("egp", 100), _manager);
        Assert.Equal(AdminError.Conflict, (await _svc.ApproveAsync(order.Id, Approve("egp", 200), _manager)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, "x"), _manager)).Error);
        Assert.Single(_events.Decided);

        var second = await AwaitingAsync();   // a second order in the same store
        _ = second;
    }

    [Fact]
    public async Task A_request_whose_order_was_cancelled_meanwhile_cannot_be_decided()
    {
        var order = await AwaitingAsync();
        SetStatus(order.Id, OrderStatus.Cancelled);
        Assert.Equal(AdminError.Conflict, (await _svc.ApproveAsync(order.Id, Approve("egp", 100), _manager)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, "x"), _manager)).Error);
        Assert.Equal(0, (await _svc.ListAsync(SpecialDiscountStatus.Pending, null, null, _manager)).Value!.Total);   // gone from the queue
    }

    [Fact]
    public async Task If_the_order_moves_during_the_decision_it_is_a_conflict_and_nobody_is_told()
    {
        var order = await AwaitingAsync();
        _store.LoseNextDecision = true;
        Assert.Equal(AdminError.Conflict, (await _svc.ApproveAsync(order.Id, Approve("egp", 100), _manager)).Error);
        Assert.Empty(_events.Decided);
    }

    [Fact]
    public async Task A_failing_sms_never_undoes_the_decision()
    {
        var order = await AwaitingAsync();
        _events.Fail = true;
        Assert.True((await _svc.ApproveAsync(order.Id, Approve("egp", 100), _manager)).Succeeded);
        Assert.Equal(SpecialDiscountStatus.Approved, _store.Requests[order.Id].Status);
    }

    [Fact]
    public async Task A_manager_sees_only_the_areas_of_their_scope()
    {
        var order = await AwaitingAsync();
        var inArea = new DeskCaller(Guid.NewGuid(), [$"area:{_area}"]);
        var elsewhere = new DeskCaller(Guid.NewGuid(), [$"area:{Guid.NewGuid()}"]);
        Assert.Equal(1, (await _svc.ListAsync(null, null, null, inArea)).Value!.Total);
        Assert.Equal(0, (await _svc.ListAsync(null, null, null, elsewhere)).Value!.Total);
        Assert.Equal(0, (await _svc.ListAsync(null, null, null, new DeskCaller(Guid.NewGuid(), []))).Value!.Total);
        Assert.True((await _svc.GetAsync(order.Id, inArea)).Succeeded);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(order.Id, elsewhere)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.ApproveAsync(order.Id, Approve("egp", 1), elsewhere)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.RejectAsync(order.Id, new DecideSpecialDiscountRequest(null, null, "x"), elsewhere)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(Guid.NewGuid(), _manager)).Error);
    }

    [Fact]
    public async Task The_queue_lists_waiting_requests_oldest_first_then_filters_by_status()
    {
        var first = await AwaitingAsync("one");
        var second = await AwaitingAsync("two");
        await _svc.RejectAsync(first.Id, new DecideSpecialDiscountRequest(null, null, "no"), _manager);
        var pending = (await _svc.ListAsync(SpecialDiscountStatus.Pending, null, null, _manager)).Value!;
        Assert.Equal([second.Id], pending.Items.Select(i => i.OrderId));
        Assert.Equal(("Al Amal", "two"), (pending.Items[0].PharmacyName, pending.Items[0].Note));
        Assert.Equal([first.Id], (await _svc.ListAsync(SpecialDiscountStatus.Rejected, null, null, _manager)).Value!.Items.Select(i => i.OrderId));
        Assert.Equal(2, (await _svc.ListAsync(null, null, null, _manager)).Value!.Total);
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync("maybe", null, null, _manager)).Error);
        Assert.Single((await _svc.ListAsync(null, 1, 1, _manager)).Value!.Items);
    }

    [Fact]
    public async Task The_pharmacy_status_shows_the_decision()
    {
        var order = await AwaitingAsync();
        await _svc.ApproveAsync(order.Id, Approve("percent", 10), _manager);
        var v = (await _svc.StatusAsync(order.Id, _pharmacist)).Value!;
        Assert.False(v.CanAsk);
        Assert.Equal((SpecialDiscountStatus.Approved, 705.60m), (v.Request!.Status, v.Request.Amount!.Value));
    }

    [Fact]
    public async Task The_desk_cannot_change_quantities_once_a_special_discount_is_set()
    {
        var order = await AwaitingAsync();
        await _svc.ApproveAsync(order.Id, Approve("percent", 10), _manager);
        var desk = new OrderDeskService(_store, _reservation, _orderEvents, new NoopAudit());
        var r = await desk.EditQuantitiesAsync(order.Id, new EditQuantitiesRequest([new QuantityEdit(_a.Id, 20)], "short"), new DeskCaller(Guid.NewGuid(), ["global"]));
        Assert.Equal(AdminError.Conflict, r.Error);
        Assert.Contains("special discount", r.Message);
        // but the desk can still accept it
        Assert.True((await desk.AcceptAsync(order.Id, new DeskCaller(Guid.NewGuid(), ["global"]))).Succeeded);
    }

    private sealed class NoopAudit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) => Task.CompletedTask;
    }
}
