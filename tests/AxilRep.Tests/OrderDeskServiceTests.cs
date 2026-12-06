using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class OrderDeskServiceTests
{
    private sealed class RecordingAudit : IAuditWriter
    {
        public List<AuditRecord> Records { get; } = [];
        public bool Fail { get; set; }
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("audit store down");
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private readonly InMemoryOrderStore _store = new();
    private readonly InMemoryPricingStore _pricing = new();
    private readonly RecordingReservation _reservation = new();
    private readonly RecordingEvents _events = new();
    private readonly RecordingAudit _audit = new();
    private readonly OrderService _orders;
    private readonly OrderDeskService _desk;
    private readonly Guid _area = Guid.NewGuid();
    private readonly PharmacyRef _pharmacy;
    private readonly OrderCaller _pharmacist = new(Guid.NewGuid(), false, []);
    private readonly DeskCaller _agent = new(Guid.NewGuid(), ["global"]);
    private readonly Product _a, _b;

    public OrderDeskServiceTests()
    {
        _orders = new OrderService(_store, new PricingService(_pricing), new FakeStock(), _reservation, new FakePoints(), _events);
        _desk = new OrderDeskService(_store, _reservation, _events, _audit);
        _pharmacy = new PharmacyRef(Guid.NewGuid(), "Al Amal", _area, true, _pharmacist.UserId);
        _store.Pharmacies.Add(_pharmacy);
        _store.PharmacyByUser[_pharmacist.UserId] = _pharmacy.Id;
        _a = AddProduct(200m, 10m, "A");
        _b = AddProduct(100m, 0m, "B");
    }

    private Product AddProduct(decimal price, decimal discount, string code)
    {
        var p = new Product(Guid.NewGuid(), code, Guid.NewGuid(), "Item " + code, "صنف " + code, null, null, price, price + 20m, discount,
            null, null, null, null, null, null, null, null, AvailabilityOverride.Auto, true);
        _store.Products.Add(p);
        return p;
    }

    /// <summary>A cash order of 4 x A (net 180 each) and 2 x B (net 100 each): gross 1000, subtotal 920, cash 18.40, net 901.60.</summary>
    private async Task<Order> PlaceAsync(string pay = PaymentMethod.Cash, PharmacyRef? pharmacy = null, OrderCaller? who = null)
    {
        var r = await _orders.PlaceAsync(new PlaceOrderRequest(null, pay, [new(_a.Id, 4), new(_b.Id, 2)]), who ?? _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        return r.Value![0];
    }

    private void SetStatus(Guid id, string status)
    {
        var i = _store.Placed.FindIndex(o => o.Id == id);
        _store.Placed[i] = _store.Placed[i] with { Status = status };
    }

    private static EditQuantitiesRequest Edit(string? reason, params (Guid Id, int Qty)[] lines) => new(lines.Select(l => new QuantityEdit(l.Id, l.Qty)).ToList(), reason);

    // ---------- scope and listing ----------

    [Fact]
    public async Task The_desk_lists_orders_across_pharmacies_oldest_first_for_the_queue_and_newest_first_otherwise()
    {
        var first = await PlaceAsync();
        var second = await PlaceAsync();
        var queue = (await _desk.ListAsync(OrderStatus.Requested, null, null, null, null, null, _agent)).Value!;
        Assert.Equal([first.Id, second.Id], queue.Items.Select(i => i.Id));
        Assert.Equal("Al Amal", queue.Items[0].PharmacyName);
        var all = (await _desk.ListAsync(null, null, null, null, null, null, _agent)).Value!;
        Assert.Equal([second.Id, first.Id], all.Items.Select(i => i.Id));
        Assert.Equal(2, all.Total);
    }

    [Fact]
    public async Task The_list_filters_by_pharmacy_area_and_order_number_and_pages()
    {
        var o1 = await PlaceAsync();
        await PlaceAsync();
        var other = new PharmacyRef(Guid.NewGuid(), "Other", Guid.NewGuid(), true, Guid.NewGuid());
        _store.Pharmacies.Add(other);
        Assert.Equal(2, (await _desk.ListAsync(null, _pharmacy.Id, null, null, null, null, _agent)).Value!.Total);
        Assert.Equal(0, (await _desk.ListAsync(null, other.Id, null, null, null, null, _agent)).Value!.Total);
        Assert.Equal(2, (await _desk.ListAsync(null, null, _area, null, null, null, _agent)).Value!.Total);
        Assert.Equal([o1.Id], (await _desk.ListAsync(null, null, null, o1.OrderNo, null, null, _agent)).Value!.Items.Select(i => i.Id));
        var page = (await _desk.ListAsync(null, null, null, null, 1, 1, _agent)).Value!;
        Assert.Equal((2, 1), (page.Total, page.Items.Count));
        Assert.Equal(AdminError.Invalid, (await _desk.ListAsync("nonsense", null, null, null, null, null, _agent)).Error);
    }

    [Fact]
    public async Task A_caller_sees_only_the_areas_of_their_scope()
    {
        var order = await PlaceAsync();
        var inArea = new DeskCaller(Guid.NewGuid(), [$"area:{_area}"]);
        var elsewhere = new DeskCaller(Guid.NewGuid(), [$"area:{Guid.NewGuid()}"]);
        var nowhere = new DeskCaller(Guid.NewGuid(), []);

        Assert.Equal(1, (await _desk.ListAsync(null, null, null, null, null, null, inArea)).Value!.Total);
        Assert.Equal(0, (await _desk.ListAsync(null, null, null, null, null, null, elsewhere)).Value!.Total);
        Assert.Equal(0, (await _desk.ListAsync(null, null, null, null, null, null, nowhere)).Value!.Total);
        Assert.Equal(0, (await _desk.ListAsync(null, null, _area, null, null, null, elsewhere)).Value!.Total);   // asking for another area's filter shows nothing

        Assert.True((await _desk.GetAsync(order.Id, inArea)).Succeeded);
        foreach (var who in new[] { elsewhere, nowhere })
        {
            Assert.Equal(AdminError.NotFound, (await _desk.GetAsync(order.Id, who)).Error);
            Assert.Equal(AdminError.NotFound, (await _desk.AcceptAsync(order.Id, who)).Error);
            Assert.Equal(AdminError.NotFound, (await _desk.RejectAsync(order.Id, new DeskReasonRequest("x"), who)).Error);
            Assert.Equal(AdminError.NotFound, (await _desk.CancelAsync(order.Id, new DeskReasonRequest(null), who)).Error);
            Assert.Equal(AdminError.NotFound, (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 1)), who)).Error);
        }
        Assert.Equal(OrderStatus.Requested, _store.Placed.Single().Status);
    }

    [Fact]
    public async Task A_pharmacy_without_an_area_is_visible_only_to_a_global_scope()
    {
        _store.Pharmacies[0] = _pharmacy with { AreaId = null };
        var order = await PlaceAsync();
        Assert.True((await _desk.GetAsync(order.Id, _agent)).Succeeded);
        Assert.Equal(AdminError.NotFound, (await _desk.GetAsync(order.Id, new DeskCaller(Guid.NewGuid(), [$"area:{_area}"]))).Error);
    }

    [Fact]
    public async Task The_detail_has_the_order_the_pharmacy_and_who_did_each_step()
    {
        var order = await PlaceAsync();
        await _desk.AcceptAsync(order.Id, _agent);
        var d = (await _desk.GetAsync(order.Id, _agent)).Value!;
        Assert.Equal(("Al Amal", _area, 2), (d.PharmacyName, d.AreaId, d.Order.Lines.Count));
        Assert.Equal(["requested", "accepted"], d.Timeline.Select(t => t.ToStatus));
        Assert.Equal(_agent.UserId, d.Timeline[1].ChangedBy);
        Assert.Equal(AdminError.NotFound, (await _desk.GetAsync(Guid.NewGuid(), _agent)).Error);
    }

    // ---------- lowering quantities ----------

    [Fact]
    public async Task Lowering_a_quantity_prices_the_order_again_from_its_own_prices_and_keeps_the_other_lines()
    {
        var order = await PlaceAsync();
        Assert.Equal(901.60m, order.Net);
        var r = await _desk.EditQuantitiesAsync(order.Id, Edit(" out of stock ", (_a.Id, 1)), _agent);
        Assert.True(r.Succeeded, r.Message);
        // A 1 x 180 + B 2 x 100 = 380; cash 2% = 7.60; net 372.40; gross 200 + 200 = 400
        var o = r.Value!.Order;
        Assert.Equal((400m, 20m, 7.60m, 372.40m), (o.Gross, o.ProductDiscount, o.CashDiscount, o.Net));
        Assert.Equal(1, o.Lines.Single(l => l.ProductId == _a.Id).QtyAccepted);
        Assert.Equal(2, o.Lines.Single(l => l.ProductId == _b.Id).QtyAccepted);
        Assert.Equal(4, o.Lines.Single(l => l.ProductId == _a.Id).QtyRequested);   // what the pharmacy asked for never changes
    }

    [Fact]
    public async Task A_price_change_after_placing_does_not_affect_the_new_totals()
    {
        var order = await PlaceAsync();
        _store.Products[0] = _a with { PharmacyPrice = 999m };
        var o = (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 2)), _agent)).Value!.Order;
        Assert.Equal(2 * 180m + 2 * 100m, o.Gross - o.ProductDiscount);   // still 180 per unit
    }

    [Fact]
    public async Task A_credit_order_has_no_cash_discount_after_the_edit()
    {
        var order = await PlaceAsync(PaymentMethod.Credit);
        var o = (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_b.Id, 1)), _agent)).Value!.Order;
        Assert.Equal((0m, 820m), (o.CashDiscount, o.Net));   // 4 x 180 + 1 x 100
    }

    [Fact]
    public async Task A_line_can_be_taken_out_with_zero_but_not_every_line()
    {
        var order = await PlaceAsync();
        var o = (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_b.Id, 0)), _agent)).Value!.Order;
        Assert.Equal(0, o.Lines.Single(l => l.ProductId == _b.Id).QtyAccepted);
        Assert.Equal(720m * 0.98m, o.Net);   // 4 x 180 less 2%
        var r = await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 0)), _agent);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Contains("Reject", r.Message);
    }

    [Fact]
    public async Task A_second_edit_builds_on_the_first()
    {
        var order = await PlaceAsync();
        await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 2)), _agent);
        var o = (await _desk.EditQuantitiesAsync(order.Id, Edit("y", (_b.Id, 1)), _agent)).Value!.Order;
        Assert.Equal((2, 1), (o.Lines.Single(l => l.ProductId == _a.Id).QtyAccepted, o.Lines.Single(l => l.ProductId == _b.Id).QtyAccepted));
        Assert.Equal((360m + 100m) * 0.98m, o.Net);
    }

    [Fact]
    public async Task The_reservation_is_resized_to_what_is_now_accepted_and_the_change_is_audited()
    {
        var order = await PlaceAsync();
        await _desk.EditQuantitiesAsync(order.Id, Edit("pharmacy asked too many", (_a.Id, 1), (_b.Id, 0)), _agent);
        var resized = Assert.Single(_reservation.Resized);
        Assert.Equal(order.Id, resized.OrderId);
        Assert.Equal([new ReservationLine(_a.Id, 1)], resized.Lines);
        var audit = Assert.Single(_audit.Records);
        Assert.Equal(("order.quantities_edited", "order", order.Id.ToString(), _agent.UserId), (audit.Action, audit.EntityType, audit.EntityId, audit.ActorUserId));
        Assert.Contains("pharmacy asked too many", audit.AfterJson);
        Assert.Contains("901.6", audit.BeforeJson);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_reason_is_required_for_a_quantity_change(string? reason)
    {
        var order = await PlaceAsync();
        Assert.Equal(AdminError.Invalid, (await _desk.EditQuantitiesAsync(order.Id, Edit(reason, (_a.Id, 1)), _agent)).Error);
        Assert.Empty(_reservation.Resized);
        Assert.Empty(_audit.Records);
    }

    [Fact]
    public async Task Bad_quantity_changes_are_refused_and_change_nothing()
    {
        var order = await PlaceAsync();
        var stranger = Guid.NewGuid();
        var bad = new[]
        {
            Edit("x", (_a.Id, 5)),                       // above what was asked
            Edit("x", (_a.Id, -1)),
            Edit("x", (stranger, 1)),                    // not in this order
            Edit("x", (_a.Id, 1), (_a.Id, 2)),           // twice
            Edit(new string('x', 501), (_a.Id, 1)),
            new EditQuantitiesRequest([], "x"),
            new EditQuantitiesRequest(null, "x"),
            new EditQuantitiesRequest(Enumerable.Range(0, 101).Select(_ => new QuantityEdit(_a.Id, 1)).ToList(), "x")
        };
        foreach (var r in bad) Assert.Equal(AdminError.Invalid, (await _desk.EditQuantitiesAsync(order.Id, r, _agent)).Error);
        Assert.Equal(901.60m, (await _desk.GetAsync(order.Id, _agent)).Value!.Order.Net);
        Assert.Null((await _desk.GetAsync(order.Id, _agent)).Value!.Order.Lines[0].QtyAccepted);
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
    public async Task Quantities_change_only_while_the_order_is_requested(string status)
    {
        var order = await PlaceAsync();
        SetStatus(order.Id, status);
        Assert.Equal(AdminError.Conflict, (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 1)), _agent)).Error);
        Assert.Empty(_store.Accepted);
    }

    [Fact]
    public async Task If_the_order_moved_while_editing_the_edit_is_a_conflict_and_nothing_follows()
    {
        var order = await PlaceAsync();
        _store.LoseNextSave = true;
        Assert.Equal(AdminError.Conflict, (await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 1)), _agent)).Error);
        Assert.Empty(_reservation.Resized);
        Assert.Empty(_audit.Records);
    }

    [Fact]
    public async Task A_failing_reservation_or_audit_never_undoes_the_saved_edit()
    {
        var order = await PlaceAsync();
        _reservation.FailResize = true;
        _audit.Fail = true;
        var r = await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 1)), _agent);
        Assert.True(r.Succeeded);
        Assert.Equal(372.40m, _store.Totals[order.Id].Net);
    }

    [Fact]
    public async Task An_order_with_a_special_discount_is_not_re_priced_by_the_desk()
    {
        var order = (await _desk.GetAsync((await PlaceAsync()).Id, _agent)).Value!.Order;
        var withDiscount = order with { SpecialDiscount = 10m };
        var (totals, error) = OrderReprice.Compute(withDiscount, new Dictionary<Guid, int> { [_a.Id] = 1 });
        Assert.Null(totals);
        Assert.Contains("special discount", error);
    }

    [Fact]
    public async Task Points_worth_more_than_the_new_total_stop_the_edit()
    {
        var order = (await _desk.GetAsync((await PlaceAsync()).Id, _agent)).Value!.Order;
        var withPoints = order with { PointsUsed = 3000, PointsValue = 300m };
        Assert.Contains("points", OrderReprice.Compute(withPoints, new Dictionary<Guid, int> { [_a.Id] = 1, [_b.Id] = 0 }).Error);
        Assert.NotNull(OrderReprice.Compute(withPoints, new Dictionary<Guid, int> { [_a.Id] = 4, [_b.Id] = 2 }).Totals);
    }

    // ---------- decisions ----------

    [Fact]
    public async Task Accepting_moves_the_order_to_the_warehouse_queue_and_accepts_untouched_lines_as_requested()
    {
        var order = await PlaceAsync();
        await _desk.EditQuantitiesAsync(order.Id, Edit("x", (_a.Id, 3)), _agent);
        var r = await _desk.AcceptAsync(order.Id, _agent);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(OrderStatus.Accepted, r.Value!.Order.Status);
        Assert.Equal(3, r.Value.Order.Lines.Single(l => l.ProductId == _a.Id).QtyAccepted);
        Assert.Equal(2, r.Value.Order.Lines.Single(l => l.ProductId == _b.Id).QtyAccepted);
        var e = Assert.Single(_events.Published);
        Assert.Equal(("requested", "accepted", _agent.UserId), (e.From, e.To, e.ChangedBy));
        Assert.Empty(_reservation.Released);   // the stock stays held until dispatch
    }

    [Fact]
    public async Task Accepting_without_any_edit_accepts_every_line_as_requested()
    {
        var order = await PlaceAsync();
        var lines = (await _desk.AcceptAsync(order.Id, _agent)).Value!.Order.Lines;
        Assert.Equal([4, 2], lines.OrderBy(l => l.Code).Select(l => l.QtyAccepted!.Value));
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
    public async Task Only_a_requested_order_can_be_accepted(string status)
    {
        var order = await PlaceAsync();
        SetStatus(order.Id, status);
        Assert.Equal(AdminError.Conflict, (await _desk.AcceptAsync(order.Id, _agent)).Error);
        Assert.Empty(_events.Published);
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_keeps_it_releases_the_stock_and_tells_the_pharmacy()
    {
        var order = await PlaceAsync();
        Assert.Equal(AdminError.Invalid, (await _desk.RejectAsync(order.Id, new DeskReasonRequest("  "), _agent)).Error);
        Assert.Equal(AdminError.Invalid, (await _desk.RejectAsync(order.Id, new DeskReasonRequest(new string('x', 501)), _agent)).Error);
        Assert.Equal(OrderStatus.Requested, _store.Placed.Single().Status);

        var r = await _desk.RejectAsync(order.Id, new DeskReasonRequest(" credit limit reached "), _agent);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(OrderStatus.Rejected, r.Value!.Order.Status);
        Assert.Equal("credit limit reached", _store.RejectReasons[order.Id]);
        Assert.Equal([order.Id], _reservation.Released);
        Assert.Equal("credit limit reached", Assert.Single(_events.Published).Reason);
        Assert.Equal("credit limit reached", r.Value.Timeline.Last().Reason);
    }

    [Theory]
    [InlineData("requested", true)]
    [InlineData("awaiting", true)]
    [InlineData("preorder", false)]   // a pre-order has not been requested yet, so there is nothing to reject
    [InlineData("accepted", false)]
    [InlineData("delivered", false)]
    [InlineData("cancelled", false)]
    [InlineData("rejected", false)]
    public async Task Reject_follows_the_lifecycle(string status, bool allowed)
    {
        var order = await PlaceAsync();
        SetStatus(order.Id, status);
        var r = await _desk.RejectAsync(order.Id, new DeskReasonRequest("no"), _agent);
        Assert.Equal(allowed, r.Succeeded);
        if (!allowed) Assert.Equal(AdminError.Conflict, r.Error);
    }

    [Theory]
    [InlineData("requested", true)]
    [InlineData("awaiting", true)]
    [InlineData("preorder", true)]
    [InlineData("accepted", false)]
    [InlineData("preparing", false)]
    [InlineData("ontheway", false)]
    [InlineData("delivered", false)]
    [InlineData("cancelled", false)]
    [InlineData("rejected", false)]
    public async Task The_desk_cancels_only_before_acceptance(string status, bool allowed)
    {
        var order = await PlaceAsync();
        SetStatus(order.Id, status);
        var r = await _desk.CancelAsync(order.Id, new DeskReasonRequest("customer called"), _agent);
        Assert.Equal(allowed, r.Succeeded);
        if (allowed) { Assert.Equal([order.Id], _reservation.Released); Assert.Equal("customer called", _store.CancelReasons[order.Id]); }
        else Assert.Equal(AdminError.Conflict, r.Error);
    }

    [Fact]
    public async Task A_decision_taken_while_someone_else_decided_is_a_conflict_and_nothing_else_happens()
    {
        var order = await PlaceAsync();
        _store.LoseNextTransition = true;
        Assert.Equal(AdminError.Conflict, (await _desk.AcceptAsync(order.Id, _agent)).Error);
        Assert.Empty(_events.Published);
        Assert.Empty(_reservation.Released);
    }

    [Fact]
    public async Task A_failing_notification_or_release_never_undoes_a_decision()
    {
        var order = await PlaceAsync();
        _events.Fail = true;
        _reservation.FailRelease = true;
        Assert.True((await _desk.RejectAsync(order.Id, new DeskReasonRequest("no"), _agent)).Succeeded);
        Assert.Equal(OrderStatus.Rejected, _store.Placed.Single().Status);
    }

    [Fact]
    public async Task The_pharmacy_sees_the_desk_decision_in_its_own_timeline_as_done_by_the_team()
    {
        var order = await PlaceAsync();
        await _desk.RejectAsync(order.Id, new DeskReasonRequest("credit limit reached"), _agent);
        var timeline = (await _orders.TimelineAsync(order.Id, _pharmacist)).Value!;
        Assert.False(timeline.Last().ByPharmacy);
        Assert.Equal("credit limit reached", timeline.Last().Reason);
        // and the pharmacy can no longer cancel it
        Assert.Equal(AdminError.Conflict, (await _orders.CancelAsync(order.Id, new CancelOrderRequest(null), _pharmacist)).Error);
    }
}
