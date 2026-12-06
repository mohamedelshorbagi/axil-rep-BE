using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class OrderServiceTests
{
    private readonly InMemoryOrderStore _store = new();
    private readonly InMemoryPricingStore _pricing = new();
    private readonly FakeStock _stock = new();
    private readonly FakePoints _points = new();
    private readonly RecordingReservation _reservation = new();
    private readonly RecordingEvents _events = new();
    private readonly OrderService _svc;
    private readonly Guid _area = Guid.NewGuid();
    private readonly PharmacyRef _pharmacy;
    private readonly OrderCaller _pharmacist = new(Guid.NewGuid(), false, []);

    public OrderServiceTests()
    {
        _svc = new OrderService(_store, new PricingService(_pricing), _stock, _reservation, _points, _events);
        _pharmacy = new PharmacyRef(Guid.NewGuid(), "Al Amal", _area, true, _pharmacist.UserId);
        _store.Pharmacies.Add(_pharmacy);
        _store.PharmacyByUser[_pharmacist.UserId] = _pharmacy.Id;
    }

    private Product AddProduct(decimal price = 100m, decimal discount = 0m, string over = AvailabilityOverride.Auto, bool active = true, string code = "P")
    {
        var p = new Product(Guid.NewGuid(), code + _store.Products.Count, Guid.NewGuid(), "Panadol", "بانادول", null, null, price, price + 20m, discount,
            null, null, null, null, null, null, null, null, over, active);
        _store.Products.Add(p);
        return p;
    }

    private static PlaceOrderRequest Req(Guid? pharmacy, string pay, int points = 0, Guid? clientId = null, params (Guid Id, int Qty)[] lines) =>
        new(pharmacy, pay, lines.Select(l => new CartLineInput(l.Id, l.Qty)).ToList(), points, null, clientId);

    private PlaceOrderRequest Own(string pay, params (Guid Id, int Qty)[] lines) => Req(null, pay, 0, null, lines);

    [Theory]
    [InlineData("auto", null, 5, 5, 0)]    // stock unknown: all in stock
    [InlineData("auto", 10, 5, 5, 0)]
    [InlineData("auto", 3, 5, 3, 2)]       // partly in stock: split the line
    [InlineData("auto", 0, 5, 0, 5)]
    [InlineData("unavailable", 99, 5, 0, 5)]
    [InlineData("available", 0, 5, 5, 0)]
    public void A_line_is_split_between_in_stock_and_pre_order(string over, int? level, int qty, int now, int later) =>
        Assert.Equal((now, later), OrderService.Split(over, level, qty));

    [Fact]
    public async Task A_pharmacy_orders_for_itself_and_the_server_prices_it_from_the_catalog()
    {
        var p = AddProduct(200m, 10m);
        var r = await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 2)), _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        var o = Assert.Single(r.Value!);
        Assert.Equal(OrderStatus.Requested, o.Status);
        Assert.Equal(_pharmacy.Id, o.PharmacyId);
        Assert.False(o.PlacedByRep);
        Assert.Equal(400m, o.Gross);
        Assert.Equal(40m, o.ProductDiscount);
        Assert.Equal(7.20m, o.CashDiscount);
        Assert.Equal(352.80m, o.Net);
        Assert.Equal(180m, o.Lines[0].UnitNetPrice);
    }

    [Fact]
    public async Task A_later_price_change_does_not_touch_an_order_already_placed()
    {
        var p = AddProduct(100m);
        var order = (await _svc.PlaceAsync(Own(PaymentMethod.Credit, (p.Id, 1)), _pharmacist)).Value![0];
        _store.Products[0] = p with { PharmacyPrice = 500m };
        var again = (await _svc.GetAsync(order.Id, _pharmacist)).Value![0];
        Assert.Equal(100m, again.Lines[0].UnitPrice);
        Assert.Equal(100m, again.Net);
    }

    [Fact]
    public async Task Out_of_stock_goods_become_a_linked_pre_order_and_only_the_in_stock_part_is_reserved()
    {
        var a = AddProduct(100m, code: "A");
        var b = AddProduct(50m, code: "B");
        _stock.Levels[a.Id] = 3;   // asked 5: 3 now, 2 later
        _stock.Levels[b.Id] = 0;   // all later
        var r = await _svc.PlaceAsync(Own(PaymentMethod.Cash, (a.Id, 5), (b.Id, 4)), _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(2, r.Value!.Count);
        var main = r.Value[0]; var pre = r.Value[1];
        Assert.Equal(OrderStatus.Requested, main.Status);
        Assert.Equal(300m, main.Gross);
        Assert.Equal(OrderStatus.Preorder, pre.Status);
        Assert.Equal(main.Id, pre.ParentOrderId);
        Assert.Equal(200m + 200m, pre.Gross);
        Assert.Equal(2, pre.Lines.Count);
        var call = Assert.Single(_reservation.Calls);
        Assert.Equal(main.Id, call.OrderId);
        Assert.Equal([new ReservationLine(a.Id, 3)], call.Lines);
    }

    [Fact]
    public async Task When_everything_is_out_of_stock_there_is_one_pre_order_and_nothing_is_reserved()
    {
        var p = AddProduct(100m, over: AvailabilityOverride.Unavailable);
        var r = await _svc.PlaceAsync(Own(PaymentMethod.Credit, (p.Id, 2)), _pharmacist);
        var o = Assert.Single(r.Value!);
        Assert.Equal(OrderStatus.Preorder, o.Status);
        Assert.Null(o.ParentOrderId);
        Assert.Empty(_reservation.Calls);
    }

    [Fact]
    public async Task Points_need_a_balance_and_go_to_the_order_that_is_fulfilled_first()
    {
        var a = AddProduct(100m, code: "A");
        var b = AddProduct(100m, code: "B");
        _stock.Levels[b.Id] = 0;
        var req = Req(null, PaymentMethod.Cash, 100, null, (a.Id, 1), (b.Id, 1));
        var none = await _svc.PlaceAsync(req, _pharmacist);
        Assert.Equal(AdminError.Invalid, none.Error);

        _points.Available = 500;
        var r = await _svc.PlaceAsync(req, _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(100, r.Value![0].PointsUsed);
        Assert.Equal(10m, r.Value[0].PointsValue);
        Assert.Equal(0, r.Value[1].PointsUsed);
    }

    [Fact]
    public async Task The_same_client_order_id_returns_the_same_orders_and_never_creates_a_second()
    {
        var a = AddProduct(100m, code: "A");
        var b = AddProduct(100m, code: "B");
        _stock.Levels[b.Id] = 0;
        var id = Guid.NewGuid();
        var req = Req(null, PaymentMethod.Cash, 0, id, (a.Id, 1), (b.Id, 1));
        var first = (await _svc.PlaceAsync(req, _pharmacist)).Value!;
        var second = await _svc.PlaceAsync(req, _pharmacist);
        Assert.True(second.Succeeded);
        Assert.Equal(first.Select(o => o.Id), second.Value!.Select(o => o.Id));
        Assert.Equal(2, _store.Placed.Count);
        Assert.Single(_reservation.Calls);
    }

    [Fact]
    public async Task Someone_elses_client_order_id_is_a_conflict_not_a_leak()
    {
        var p = AddProduct();
        var id = Guid.NewGuid();
        await _svc.PlaceAsync(Req(null, PaymentMethod.Cash, 0, id, (p.Id, 1)), _pharmacist);
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        var r = await _svc.PlaceAsync(Req(null, PaymentMethod.Cash, 0, id, (p.Id, 1)), stranger);
        Assert.Equal(AdminError.Conflict, r.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bank")]
    public async Task The_payment_method_must_be_cash_or_credit(string? pay)
    {
        var p = AddProduct();
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Req(null, pay!, 0, null, (p.Id, 1)), _pharmacist)).Error);
    }

    [Fact]
    public async Task The_cart_is_validated()
    {
        var p = AddProduct();
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash), _pharmacist)).Error);                               // empty
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 0)), _pharmacist)).Error);                   // qty 0
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, OrderService.MaxQty + 1)), _pharmacist)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (Guid.NewGuid(), 1)), _pharmacist)).Error);         // unknown product
        var off = AddProduct(active: false);
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (off.Id, 1)), _pharmacist)).Error);                 // inactive
        var many = Enumerable.Range(0, OrderService.MaxLines + 1).Select(_ => (AddProduct().Id, 1)).ToArray();
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, many), _pharmacist)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 1)) with { Note = new string('x', 501) }, _pharmacist)).Error);
        Assert.Empty(_store.Placed);
    }

    [Fact]
    public async Task The_same_product_listed_twice_is_merged_into_one_line()
    {
        var p = AddProduct(10m);
        var o = (await _svc.PlaceAsync(Own(PaymentMethod.Credit, (p.Id, 2), (p.Id, 3)), _pharmacist)).Value![0];
        var line = Assert.Single(o.Lines);
        Assert.Equal(5, line.QtyRequested);
    }

    [Fact]
    public async Task Staff_can_order_for_a_pharmacy_only_with_the_permission_and_inside_their_scope()
    {
        var p = AddProduct();
        var rep = new OrderCaller(Guid.NewGuid(), true, [$"area:{_area}"]);
        var r = await _svc.PlaceAsync(Req(_pharmacy.Id, PaymentMethod.Cash, 0, null, (p.Id, 1)), rep);
        Assert.True(r.Succeeded, r.Message);
        Assert.True(r.Value![0].PlacedByRep);

        var elsewhere = new OrderCaller(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]);
        Assert.Equal(AdminError.Forbidden, (await _svc.PlaceAsync(Req(_pharmacy.Id, PaymentMethod.Cash, 0, null, (p.Id, 1)), elsewhere)).Error);
        var global = new OrderCaller(Guid.NewGuid(), true, ["global"]);
        Assert.True((await _svc.PlaceAsync(Req(_pharmacy.Id, PaymentMethod.Cash, 0, null, (p.Id, 1)), global)).Succeeded);
        var noPermission = new OrderCaller(Guid.NewGuid(), false, ["global"]);
        Assert.Equal(AdminError.Forbidden, (await _svc.PlaceAsync(Req(_pharmacy.Id, PaymentMethod.Cash, 0, null, (p.Id, 1)), noPermission)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.PlaceAsync(Req(Guid.NewGuid(), PaymentMethod.Cash, 0, null, (p.Id, 1)), global)).Error);
    }

    [Fact]
    public async Task A_pharmacy_cannot_order_for_another_pharmacy_and_an_account_without_a_pharmacy_cannot_order_for_itself()
    {
        var p = AddProduct();
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        Assert.Equal(AdminError.Forbidden, (await _svc.PlaceAsync(Req(other.Id, PaymentMethod.Cash, 0, null, (p.Id, 1)), _pharmacist)).Error);
        var nobody = new OrderCaller(Guid.NewGuid(), false, []);
        Assert.Equal(AdminError.Forbidden, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 1)), nobody)).Error);
    }

    [Fact]
    public async Task An_inactive_pharmacy_cannot_order()
    {
        var p = AddProduct();
        _store.Pharmacies[0] = _pharmacy with { Active = false };
        Assert.Equal(AdminError.Invalid, (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 1)), _pharmacist)).Error);
    }

    [Fact]
    public async Task Another_pharmacy_cannot_read_an_order_and_gets_not_found()
    {
        var p = AddProduct();
        var order = (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (p.Id, 1)), _pharmacist)).Value![0];
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(order.Id, stranger)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.ReorderAsync(order.Id, stranger)).Error);
        Assert.True((await _svc.GetAsync(order.Id, _pharmacist)).Succeeded);
    }

    [Fact]
    public async Task A_quote_matches_the_placed_order_and_saves_nothing()
    {
        var p = AddProduct(200m, 10m);
        var req = Own(PaymentMethod.Cash, (p.Id, 2));
        var quote = (await _svc.QuoteAsync(req, _pharmacist)).Value!;
        Assert.Empty(_store.Placed);
        var order = (await _svc.PlaceAsync(req, _pharmacist)).Value![0];
        Assert.Equal(quote.Main!.Price.Net, order.Net);
    }

    // ---------- saved carts and reorder ----------

    [Fact]
    public async Task Saved_carts_can_be_created_renamed_read_with_current_prices_and_deleted()
    {
        var p = AddProduct(100m, 10m);
        var made = await _svc.CreateCartAsync(new SavedCartInput(null, " Monthly ", [new(p.Id, 3)]), _pharmacist);
        Assert.True(made.Succeeded, made.Message);
        Assert.Equal("Monthly", made.Value!.Name);
        Assert.Equal(90m, made.Value.Lines[0].UnitNetPrice);

        _store.Products[0] = p with { PharmacyPrice = 200m };
        var read = (await _svc.GetCartAsync(made.Value.Id!.Value, _pharmacist)).Value!;
        Assert.Equal(180m, read.Lines[0].UnitNetPrice);

        var renamed = await _svc.UpdateCartAsync(made.Value.Id.Value, new SavedCartInput(null, "Weekly", [new(p.Id, 1)]), _pharmacist);
        Assert.Equal("Weekly", renamed.Value!.Name);
        Assert.Single((await _svc.ListCartsAsync(null, _pharmacist)).Value!);

        Assert.True((await _svc.DeleteCartAsync(made.Value.Id.Value, _pharmacist)).Succeeded);
        Assert.Empty((await _svc.ListCartsAsync(null, _pharmacist)).Value!);
        Assert.Equal(AdminError.NotFound, (await _svc.GetCartAsync(made.Value.Id.Value, _pharmacist)).Error);
    }

    [Fact]
    public async Task A_saved_cart_name_is_unique_per_pharmacy_ignoring_case_and_spaces()
    {
        var p = AddProduct();
        await _svc.CreateCartAsync(new SavedCartInput(null, "Monthly", [new(p.Id, 1)]), _pharmacist);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateCartAsync(new SavedCartInput(null, "  monthly ", [new(p.Id, 1)]), _pharmacist)).Error);
        var other = await _svc.CreateCartAsync(new SavedCartInput(null, "Other", [new(p.Id, 1)]), _pharmacist);
        Assert.Equal(AdminError.Conflict, (await _svc.UpdateCartAsync(other.Value!.Id!.Value, new SavedCartInput(null, "MONTHLY", [new(p.Id, 1)]), _pharmacist)).Error);
        Assert.True((await _svc.UpdateCartAsync(other.Value.Id.Value, new SavedCartInput(null, "Other", [new(p.Id, 2)]), _pharmacist)).Succeeded);   // keeping its own name is fine
    }

    [Fact]
    public async Task Saved_cart_input_is_validated_and_limited()
    {
        var p = AddProduct();
        Assert.Equal(AdminError.Invalid, (await _svc.CreateCartAsync(new SavedCartInput(null, " ", [new(p.Id, 1)]), _pharmacist)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateCartAsync(new SavedCartInput(null, new string('n', 81), [new(p.Id, 1)]), _pharmacist)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateCartAsync(new SavedCartInput(null, "A", []), _pharmacist)).Error);
        for (var i = 0; i < OrderService.MaxSavedCarts; i++)
            Assert.True((await _svc.CreateCartAsync(new SavedCartInput(null, "C" + i, [new(p.Id, 1)]), _pharmacist)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateCartAsync(new SavedCartInput(null, "One more", [new(p.Id, 1)]), _pharmacist)).Error);
    }

    [Fact]
    public async Task Another_pharmacy_cannot_see_or_change_a_saved_cart()
    {
        var p = AddProduct();
        var cart = (await _svc.CreateCartAsync(new SavedCartInput(null, "Mine", [new(p.Id, 1)]), _pharmacist)).Value!;
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        Assert.Equal(AdminError.NotFound, (await _svc.GetCartAsync(cart.Id!.Value, stranger)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.DeleteCartAsync(cart.Id.Value, stranger)).Error);
        Assert.Empty((await _svc.ListCartsAsync(null, stranger)).Value!);
    }

    [Fact]
    public async Task Reorder_rebuilds_the_cart_at_todays_prices_and_names_products_that_are_gone()
    {
        var a = AddProduct(100m, code: "A");
        var b = AddProduct(50m, code: "B");
        _stock.Levels[b.Id] = 0;
        var placed = (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (a.Id, 2), (b.Id, 3)), _pharmacist)).Value!;
        Assert.Equal(2, placed.Count);   // split: a now, b pre-order

        _store.Products[0] = a with { PharmacyPrice = 120m };
        _store.Products[1] = b with { Active = false };
        var cart = (await _svc.ReorderAsync(placed[0].Id, _pharmacist)).Value!;
        var line = Assert.Single(cart.Lines);
        Assert.Equal(a.Id, line.ProductId);
        Assert.Equal(2, line.Qty);
        Assert.Equal(120m, line.UnitPrice);
        Assert.Equal([b.Id], cart.Unavailable);
    }

    [Fact]
    public async Task Reorder_of_a_split_order_asks_for_the_whole_original_quantity()
    {
        var a = AddProduct(100m);
        _stock.Levels[a.Id] = 3;
        var placed = (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (a.Id, 5)), _pharmacist)).Value!;
        Assert.Equal(2, placed.Count);
        _stock.Levels[a.Id] = 100;
        var cart = (await _svc.ReorderAsync(placed[0].Id, _pharmacist)).Value!;
        Assert.Equal(5, Assert.Single(cart.Lines).Qty);
        Assert.False(cart.Lines[0].PreOrder);
    }

    // ---------- tracking and cancelling ----------

    private async Task<Order> PlaceOneAsync(params (Guid Id, int Qty)[] lines) =>
        (await _svc.PlaceAsync(Own(PaymentMethod.Cash, lines), _pharmacist)).Value![0];

    private static OrderCaller Staff(params string[] scopes) => new(Guid.NewGuid(), true, scopes);

    [Fact]
    public async Task The_pharmacy_lists_its_own_orders_newest_first_with_a_status_filter_and_paging()
    {
        var p = AddProduct();
        var first = await PlaceOneAsync((p.Id, 1));
        var second = await PlaceOneAsync((p.Id, 2));
        await PlaceOneAsync((p.Id, 3));
        await _svc.CancelAsync(first.Id, new CancelOrderRequest(null), _pharmacist);

        var all = (await _svc.ListAsync(null, null, null, null, _pharmacist)).Value!;
        Assert.Equal(3, all.Total);
        Assert.Equal(3, all.Items.Count);
        Assert.True(all.Items[0].CreatedAt >= all.Items[1].CreatedAt);
        Assert.Equal(1, all.Items.Last().LineCount);

        var cancelled = (await _svc.ListAsync(null, OrderStatus.Cancelled, null, null, _pharmacist)).Value!;
        Assert.Equal([first.Id], cancelled.Items.Select(i => i.Id));
        var paged = (await _svc.ListAsync(null, null, 1, 1, _pharmacist)).Value!;
        Assert.Equal((3, 1), (paged.Total, paged.Items.Count));
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(null, "nonsense", null, null, _pharmacist)).Error);
        Assert.Equal(OrderService.MaxPage, 100);
        Assert.Contains(second.Id, all.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task A_list_never_shows_another_pharmacys_orders()
    {
        var p = AddProduct();
        await PlaceOneAsync((p.Id, 1));
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        Assert.Equal(0, (await _svc.ListAsync(null, null, null, null, stranger)).Value!.Total);
        Assert.Equal(AdminError.Forbidden, (await _svc.ListAsync(_pharmacy.Id, null, null, null, stranger)).Error);
        Assert.Equal(1, (await _svc.ListAsync(_pharmacy.Id, null, null, null, Staff("global"))).Value!.Total);
        Assert.Equal(AdminError.Forbidden, (await _svc.ListAsync(_pharmacy.Id, null, null, null, Staff($"area:{Guid.NewGuid()}"))).Error);
    }

    [Fact]
    public async Task A_pharmacy_cancels_a_requested_order_and_the_stock_is_released_and_the_timeline_shows_it()
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 2));
        var r = await _svc.CancelAsync(order.Id, new CancelOrderRequest("  Ordered by mistake "), _pharmacist);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(OrderStatus.Cancelled, r.Value!.Status);
        Assert.Equal("Ordered by mistake", _store.CancelReasons[order.Id]);
        Assert.Equal([order.Id], _reservation.Released);
        var e = Assert.Single(_events.Published);
        Assert.Equal((order.Id, "requested", "cancelled", _pharmacist.UserId), (e.OrderId, e.From, e.To, e.ChangedBy));

        var timeline = (await _svc.TimelineAsync(order.Id, _pharmacist)).Value!;
        Assert.Equal(["requested", "cancelled"], timeline.Select(t => t.ToStatus));
        Assert.Null(timeline[0].FromStatus);
        Assert.All(timeline, t => Assert.True(t.ByPharmacy));
        Assert.Equal("Ordered by mistake", timeline[1].Reason);
    }

    [Fact]
    public async Task Staff_actions_show_as_not_by_the_pharmacy_in_the_timeline()
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 1));
        await _svc.CancelAsync(order.Id, new CancelOrderRequest(null), Staff("global"));
        var timeline = (await _svc.TimelineAsync(order.Id, _pharmacist)).Value!;
        Assert.True(timeline[0].ByPharmacy);
        Assert.False(timeline[1].ByPharmacy);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("preparing")]
    [InlineData("ontheway")]
    [InlineData("delivered")]
    [InlineData("rejected")]
    [InlineData("cancelled")]
    public async Task An_order_that_is_accepted_or_later_cannot_be_cancelled(string status)
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 1));
        var i = _store.Placed.FindIndex(o => o.Id == order.Id);
        _store.Placed[i] = _store.Placed[i] with { Status = status };
        var r = await _svc.CancelAsync(order.Id, new CancelOrderRequest(null), _pharmacist);
        Assert.Equal(AdminError.Conflict, r.Error);
        Assert.Equal(status, _store.Placed[i].Status);
        Assert.Empty(_reservation.Released);
        Assert.Empty(_events.Published);
    }

    [Fact]
    public async Task A_pre_order_and_an_awaiting_order_can_be_cancelled()
    {
        var p = AddProduct(over: AvailabilityOverride.Unavailable);
        var pre = await PlaceOneAsync((p.Id, 1));
        Assert.Equal(OrderStatus.Preorder, pre.Status);
        Assert.True((await _svc.CancelAsync(pre.Id, new CancelOrderRequest(null), _pharmacist)).Succeeded);

        var q = AddProduct();
        var awaiting = await PlaceOneAsync((q.Id, 1));
        var i = _store.Placed.FindIndex(o => o.Id == awaiting.Id);
        _store.Placed[i] = _store.Placed[i] with { Status = OrderStatus.Awaiting };
        Assert.True((await _svc.CancelAsync(awaiting.Id, new CancelOrderRequest(null), _pharmacist)).Succeeded);
    }

    [Fact]
    public async Task Cancelling_the_main_part_of_a_split_order_leaves_the_pre_order_part()
    {
        var a = AddProduct(code: "A");
        var b = AddProduct(code: "B");
        _stock.Levels[b.Id] = 0;
        var placed = (await _svc.PlaceAsync(Own(PaymentMethod.Cash, (a.Id, 1), (b.Id, 1)), _pharmacist)).Value!;
        await _svc.CancelAsync(placed[0].Id, new CancelOrderRequest(null), _pharmacist);
        Assert.Equal(OrderStatus.Preorder, (await _svc.GetAsync(placed[1].Id, _pharmacist)).Value![0].Status);
    }

    [Fact]
    public async Task Cancel_checks_who_asks_and_the_reason_length()
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 1));
        var other = new PharmacyRef(Guid.NewGuid(), "Other", _area, true);
        _store.Pharmacies.Add(other);
        var stranger = new OrderCaller(Guid.NewGuid(), false, []);
        _store.PharmacyByUser[stranger.UserId] = other.Id;
        Assert.Equal(AdminError.NotFound, (await _svc.CancelAsync(order.Id, new CancelOrderRequest(null), stranger)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.CancelAsync(Guid.NewGuid(), new CancelOrderRequest(null), _pharmacist)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.TimelineAsync(order.Id, stranger)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CancelAsync(order.Id, new CancelOrderRequest(new string('x', 501)), _pharmacist)).Error);
        Assert.Equal(OrderStatus.Requested, _store.Placed.Single(o => o.Id == order.Id).Status);
    }

    [Fact]
    public async Task If_someone_else_moved_the_order_first_the_cancel_is_a_conflict_and_nothing_else_happens()
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 1));
        _store.LoseNextTransition = true;
        Assert.Equal(AdminError.Conflict, (await _svc.CancelAsync(order.Id, new CancelOrderRequest(null), _pharmacist)).Error);
        Assert.Empty(_reservation.Released);
        Assert.Empty(_events.Published);
    }

    [Fact]
    public async Task A_failing_stock_release_or_notification_never_undoes_the_cancellation()
    {
        var p = AddProduct();
        var order = await PlaceOneAsync((p.Id, 1));
        _reservation.FailRelease = true;
        _events.Fail = true;
        var r = await _svc.CancelAsync(order.Id, new CancelOrderRequest(null), _pharmacist);
        Assert.True(r.Succeeded);
        Assert.Equal(OrderStatus.Cancelled, _store.Placed.Single(o => o.Id == order.Id).Status);
    }
}
