using AxilRep.Application.Admin;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class InventoryServiceTests
{
    private sealed class NoopAudit : IAuditWriter
    {
        public bool Fail { get; set; }
        public int Written { get; private set; }
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) { if (Fail) throw new InvalidOperationException("audit down"); Written++; return Task.CompletedTask; }
    }

    private readonly InMemoryInventoryStore _stock = new();
    private readonly InMemoryOrderStore _orders = new();
    private readonly RecordingEvents _events = new();
    private readonly NoopAudit _audit = new();
    private readonly InventoryService _svc;
    private readonly Guid _product = Guid.NewGuid();
    private readonly Guid _by = Guid.NewGuid();
    private static DateOnly Soon(int days = 200) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(days);

    public InventoryServiceTests()
    {
        _svc = new InventoryService(_stock, _orders, _events, _audit);
        _stock.KnownProducts.Add(_product);
    }

    private Task<AdminResult<StockBatchView>> Receive(int units, string batch = "B1", DateOnly? expiry = null, Guid? product = null) =>
        _svc.ReceiveAsync(new ReceiveStockRequest(product ?? _product, batch, expiry ?? Soon(), units, null), _by);

    private async Task<Guid> PreorderAsync(int qty, Guid? product = null)
    {
        var id = Guid.NewGuid(); var p = product ?? _product;
        var line = new PricedLine(p, "P", "Product", "منتج", qty, 10m, 0m, 10m, qty * 10m, qty * 10m);
        var price = new PriceBreakdown([line], qty * 10m, 0m, qty * 10m, 0m, 0m, 0, 0m, qty * 10m, false);
        await _orders.PlaceAsync([new NewOrder(id, Guid.NewGuid(), null, false, null, OrderStatus.Preorder, PaymentMethod.Cash, null, price)]);
        _stock.PreorderIds.Add(id);
        return id;
    }

    [Fact]
    public async Task Receiving_creates_a_batch_adds_to_it_and_audits()
    {
        var first = await Receive(30);
        Assert.True(first.Succeeded);
        Assert.Equal(30, first.Value!.Units);
        var again = await Receive(20);
        Assert.Equal(50, again.Value!.Units);
        Assert.Equal(first.Value.Id, again.Value.Id);
        Assert.Equal(2, _audit.Written);
    }

    [Theory]
    [InlineData(0, "B1", 200)]
    [InlineData(-3, "B1", 200)]
    [InlineData(5, "", 200)]
    [InlineData(5, "B1", -1)]
    public async Task Receiving_needs_units_a_batch_number_and_a_future_expiry(int units, string batch, int days)
    {
        var r = await Receive(units, batch, Soon(days));
        Assert.False(r.Succeeded);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_stock.Batches);
    }

    [Fact]
    public async Task A_batch_number_cannot_come_back_with_another_expiry_and_unknown_products_are_refused()
    {
        await Receive(10, "B1", Soon(100));
        var clash = await Receive(5, "B1", Soon(300));
        Assert.Equal(AdminError.Conflict, clash.Error);
        var none = await Receive(5, "B9", null, Guid.NewGuid());
        Assert.Equal(AdminError.NotFound, none.Error);
        Assert.Equal(10, _stock.Batches.Single().Units);
    }

    [Fact]
    public async Task A_failed_audit_never_undoes_the_receipt()
    {
        _audit.Fail = true;
        var r = await Receive(10);
        Assert.True(r.Succeeded);
        Assert.Equal(10, _stock.Batches.Single().Units);
    }

    [Fact]
    public async Task Receiving_releases_the_oldest_preorders_that_can_be_held_in_full()
    {
        var older = await PreorderAsync(6);
        var newer = await PreorderAsync(6);
        await Receive(10);
        // 10 units cover the older one (6) but not the newer (needs 6, only 4 free): it keeps waiting and holds nothing
        Assert.Equal(OrderStatus.Requested, (await _orders.GetOrderAsync(older))!.Status);
        Assert.Equal(OrderStatus.Preorder, (await _orders.GetOrderAsync(newer))!.Status);
        Assert.False(_stock.HeldBy.ContainsKey((newer, _product)));
        Assert.Equal(6, _stock.HeldBy[(older, _product)]);
        Assert.Contains(_events.Published, e => e.OrderId == older && e.To == OrderStatus.Requested);
        // the next delivery covers the other one
        await Receive(5, "B2");
        Assert.Equal(OrderStatus.Requested, (await _orders.GetOrderAsync(newer))!.Status);
    }

    [Fact]
    public async Task A_failing_notification_does_not_stop_the_release_or_the_receipt()
    {
        var id = await PreorderAsync(3);
        _events.Fail = true;
        var r = await Receive(5);
        Assert.True(r.Succeeded);
        Assert.Equal(OrderStatus.Requested, (await _orders.GetOrderAsync(id))!.Status);
    }

    [Fact]
    public async Task A_preorder_that_changed_meanwhile_gives_its_hold_back()
    {
        var id = await PreorderAsync(3);
        _orders.LoseNextTransition = true;
        await Receive(5);
        Assert.False(_stock.HeldBy.ContainsKey((id, _product)));
        Assert.Equal(5, (await _stock.GetLevelAsync(_product))!.Available);
    }

    [Fact]
    public async Task Counting_needs_a_note_logs_the_difference_and_releases_preorders_when_stock_rises()
    {
        var b = (await Receive(10)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.CountAsync(new CountStockRequest(b.Id, 4, null), _by)).Error);
        var down = await _svc.CountAsync(new CountStockRequest(b.Id, 4, "damaged in shelf"), _by);
        Assert.Equal(4, down.Value!.Units);
        Assert.Contains(_stock.Log, l => l.Type == MovementType.Adjustment && l.Units == -6);
        var pre = await PreorderAsync(9);
        await _svc.CountAsync(new CountStockRequest(b.Id, 12, "found a carton"), _by);
        Assert.Equal(OrderStatus.Requested, (await _orders.GetOrderAsync(pre))!.Status);
        Assert.Equal(AdminError.NotFound, (await _svc.CountAsync(new CountStockRequest(Guid.NewGuid(), 1, "x"), _by)).Error);
    }

    [Fact]
    public async Task Write_off_needs_a_note_and_cannot_take_more_than_the_batch_or_stock_other_orders_hold()
    {
        var b = (await Receive(10)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.WriteOffAsync(new WriteOffRequest(b.Id, 2, null), _by)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.WriteOffAsync(new WriteOffRequest(b.Id, 11, "expired"), _by)).Error);
        await _stock.ReserveAsync(Guid.NewGuid(), [new ReservationLine(_product, 8)]);
        var held = await _svc.WriteOffAsync(new WriteOffRequest(b.Id, 5, "expired"), _by);
        Assert.Equal(AdminError.Conflict, held.Error);
        Assert.Contains("hold", held.Message);
        var ok = await _svc.WriteOffAsync(new WriteOffRequest(b.Id, 2, "expired"), _by);
        Assert.Equal(8, ok.Value!.Units);
    }

    [Fact]
    public async Task Minimum_levels_flag_low_stock_and_unknown_products_are_refused()
    {
        await Receive(10);
        Assert.Equal(AdminError.Invalid, (await _svc.SetMinLevelAsync(_product, new SetMinLevelRequest(-1), _by)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetMinLevelAsync(Guid.NewGuid(), new SetMinLevelRequest(5), _by)).Error);
        var level = await _svc.SetMinLevelAsync(_product, new SetMinLevelRequest(10), _by);
        Assert.True(level.Value!.Low);
        var low = await _svc.ListAsync(null, true, null, null);
        Assert.Single(low.Value!.Items);
    }

    [Fact]
    public async Task The_shop_sees_free_units_and_holds_are_resized_and_released()
    {
        await Receive(10);
        var order = Guid.NewGuid();
        var reservation = new InventoryStockReservation(_stock);
        var availability = new InventoryStockAvailability(_stock);
        await reservation.ReserveAsync(order, [new ReservationLine(_product, 7)]);
        Assert.Equal(3, (await availability.GetAvailableAsync([_product]))[_product]);
        await reservation.ResizeAsync(order, [new ReservationLine(_product, 4)]);
        Assert.Equal(6, (await availability.GetAvailableAsync([_product]))[_product]);
        await reservation.ReleaseAsync(order);
        Assert.Equal(10, (await availability.GetAvailableAsync([_product]))[_product]);
    }

    [Fact]
    public async Task Issuing_takes_the_earliest_expiry_first_and_skips_expired_batches()
    {
        await _stock.ReceiveAsync(_product, "OLD", Soon(-5), 5, null, null);
        await _stock.ReceiveAsync(_product, "LATE", Soon(300), 5, null, null);
        await _stock.ReceiveAsync(_product, "SOON", Soon(30), 5, null, null);
        var order = Guid.NewGuid();
        await _stock.ReserveAsync(order, [new ReservationLine(_product, 8)]);
        var r = await _stock.IssueAsync(order, null);
        Assert.Equal(8, r.Issued.Single().Qty);
        Assert.Empty(r.Short);
        Assert.Equal(5, _stock.Batches.Single(b => b.No == "OLD").Units);
        Assert.Equal(0, _stock.Batches.Single(b => b.No == "SOON").Units);
        Assert.Equal(2, _stock.Batches.Single(b => b.No == "LATE").Units);
    }
}
