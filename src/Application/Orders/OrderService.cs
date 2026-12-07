using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Catalog;
using AxilRep.Application.Pricing;

namespace AxilRep.Application.Orders;

public sealed class OrderService(
    IOrderStore store, PricingService pricing, IStockAvailability stock, IStockReservation reservation, IPointsBalance points, IOrderEvents events)
{
    public const int MaxLines = 100, MaxQty = 10_000, MaxNote = 500, MaxSavedCarts = 50, MaxCartName = 80;

    // ---------- pricing and placement ----------

    /// <summary>Prices a cart exactly as placing it would, without saving. Used by the cart screen for totals.</summary>
    public async Task<AdminResult<OrderPlan>> QuoteAsync(PlaceOrderRequest r, OrderCaller who, CancellationToken ct = default) => await PlanAsync(r, who, ct);

    public async Task<AdminResult<IReadOnlyList<Order>>> PlaceAsync(PlaceOrderRequest r, OrderCaller who, CancellationToken ct = default, string? ip = null)
    {
        if (r.ClientOrderId is { } replay)
        {
            var existing = await store.GetOrderAsync(replay, ct);
            if (existing is not null) return await ReplayAsync(existing, who, ct);
        }

        var planned = await PlanAsync(r, who, ct);
        if (!planned.Succeeded) return AdminResult<IReadOnlyList<Order>>.Fail(planned.Error!.Value, planned.Message!);
        var plan = planned.Value!;

        var mainId = r.ClientOrderId ?? Guid.NewGuid();
        var head = plan.Main ?? plan.PreOrder!;
        // a rep ordering for a pharmacy leaves a trace of who acted for whom (the pharmacy's own account, when it has one)
        var audit = plan.PlacedByRep
            ? new AuditRecord(who.UserId, "order.place_on_behalf", "customer_order", mainId.ToString(), null,
                System.Text.Json.JsonSerializer.Serialize(new { pharmacyId = plan.Pharmacy.Id, actorUserId = who.UserId, paymentMethod = plan.PaymentMethod, net = head.Price.Net, lines = head.Price.Lines.Count, points = head.Price.PointsUsed }),
                ip, null, plan.Pharmacy.UserId)
            : null;
        var orders = new List<NewOrder> { New(mainId, null, head) with { Audit = audit } };
        if (plan.Main is not null && plan.PreOrder is not null) orders.Add(New(Guid.NewGuid(), mainId, plan.PreOrder));

        NewOrder New(Guid id, Guid? parent, PlannedOrder o) =>
            new(id, plan.Pharmacy.Id, who.UserId, plan.PlacedByRep, parent, o.Status, plan.PaymentMethod, plan.Note, o.Price);

        if (!await store.PlaceAsync(orders, ct))
        {
            var raced = await store.GetOrderAsync(mainId, ct);
            return raced is null ? AdminResult<IReadOnlyList<Order>>.Fail(AdminError.Conflict, "The order could not be saved, please try again") : await ReplayAsync(raced, who, ct);
        }

        // stock is reserved from the moment the order is placed; a pre-order reserves nothing until stock arrives
        if (plan.Main is not null)
            await reservation.ReserveAsync(mainId, plan.Main.Price.Lines.Select(l => new ReservationLine(l.ProductId, l.Qty)).ToList(), ct);

        var saved = new List<Order>();
        foreach (var o in orders) saved.Add((await store.GetOrderAsync(o.Id, ct))!);
        return AdminResult<IReadOnlyList<Order>>.Ok(saved);
    }

    private async Task<AdminResult<IReadOnlyList<Order>>> ReplayAsync(Order existing, OrderCaller who, CancellationToken ct)
    {
        var allowed = await CanAccessPharmacyAsync(existing.PharmacyId, who, ct);
        if (!allowed.Succeeded) return AdminResult<IReadOnlyList<Order>>.Fail(AdminError.Conflict, "This order id is already used");
        var all = new List<Order> { existing };
        all.AddRange(await store.GetChildOrdersAsync(existing.Id, ct));
        return AdminResult<IReadOnlyList<Order>>.Ok(all);
    }

    private async Task<AdminResult<OrderPlan>> PlanAsync(PlaceOrderRequest r, OrderCaller who, CancellationToken ct)
    {
        var pharmacyResult = await ResolvePharmacyAsync(r.PharmacyId, who, ct);
        if (!pharmacyResult.Succeeded) return AdminResult<OrderPlan>.Fail(pharmacyResult.Error!.Value, pharmacyResult.Message!);
        var pharmacy = pharmacyResult.Value!;
        var byRep = r.PharmacyId is not null && r.PharmacyId != (await store.GetPharmacyForUserAsync(who.UserId, ct))?.Id;

        if (r.PaymentMethod is null || !PaymentMethod.All.Contains(r.PaymentMethod))
            return AdminResult<OrderPlan>.Fail(AdminError.Invalid, "Payment method must be cash or credit");
        var note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim();
        if ((note?.Length ?? 0) > MaxNote) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, $"The note is limited to {MaxNote} characters");

        var cart = NormaliseLines(r.Lines);
        if (cart.Error is not null) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, cart.Error);

        var products = (await store.GetProductsAsync(cart.Lines.Select(l => l.ProductId).ToList(), ct)).ToDictionary(p => p.Id);
        var missing = cart.Lines.Where(l => !products.TryGetValue(l.ProductId, out var p) || !p.Active).Select(l => l.ProductId).ToList();
        if (missing.Count > 0) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, "Some products are not available: " + string.Join(", ", missing));

        var levels = await stock.GetAvailableAsync(cart.Lines.Select(l => l.ProductId).ToList(), ct);
        var inStock = new List<PriceInput>();
        var preorder = new List<PriceInput>();
        foreach (var line in cart.Lines)
        {
            var p = products[line.ProductId];
            int? level = levels.TryGetValue(p.Id, out var n) ? n : null;
            var (now, later) = Split(p.AvailabilityOverride, level, line.Qty);
            if (now > 0) inStock.Add(ToInput(p, now));
            if (later > 0) preorder.Add(ToInput(p, later));
        }

        if (r.PointsToUse < 0) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, "Points cannot be negative");
        if (r.PointsToUse > 0 && r.PointsToUse > await points.GetAvailableAsync(pharmacy.Id, ct))
            return AdminResult<OrderPlan>.Fail(AdminError.Invalid, "The pharmacy does not have enough points");

        var rules = await pricing.GetSnapshotAsync(ct);
        // points go to the order that is fulfilled first
        PlannedOrder? main = null, pre = null;
        if (inStock.Count > 0)
        {
            var (price, error) = PriceEngine.Price(inStock, r.PaymentMethod, rules, r.PointsToUse);
            if (price is null) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, error!);
            main = new PlannedOrder(OrderStatus.Requested, price);
        }
        if (preorder.Count > 0)
        {
            var (price, error) = PriceEngine.Price(preorder, r.PaymentMethod, rules, main is null ? r.PointsToUse : 0);
            if (price is null) return AdminResult<OrderPlan>.Fail(AdminError.Invalid, error!);
            pre = new PlannedOrder(OrderStatus.Preorder, price);
        }
        return AdminResult<OrderPlan>.Ok(new OrderPlan(pharmacy, byRep, r.PaymentMethod, note, main, pre));
    }

    /// <summary>How many units can be fulfilled now and how many wait as a pre-order. "available" forces in stock, "unavailable" forces pre-order,
    /// and with "auto" unknown stock counts as in stock, so the same rule as <see cref="CatalogService.IsPreOrder"/> holds when the stock is partly there.</summary>
    public static (int Now, int Later) Split(string availabilityOverride, int? availableStock, int qty) => availabilityOverride switch
    {
        AvailabilityOverride.Unavailable => (0, qty),
        AvailabilityOverride.Available => (qty, 0),
        _ => availableStock is null ? (qty, 0) : availableStock <= 0 ? (0, qty) : availableStock >= qty ? (qty, 0) : (availableStock.Value, qty - availableStock.Value)
    };

    private static PriceInput ToInput(Product p, int qty) => new(p.Id, p.Code, p.NameEn, p.NameAr, p.PharmacyPrice, p.ProductDiscountPct, qty);

    /// <summary>Checks the cart shape and merges the same product listed twice into one line.</summary>
    private static (IReadOnlyList<CartLineInput> Lines, string? Error) NormaliseLines(IReadOnlyList<CartLineInput>? lines)
    {
        if (lines is null || lines.Count == 0) return ([], "The cart is empty");
        if (lines.Count > MaxLines) return ([], $"A cart can have at most {MaxLines} products");
        if (lines.Any(l => l.ProductId == Guid.Empty || l.Qty < 1 || l.Qty > MaxQty)) return ([], $"Each quantity must be between 1 and {MaxQty}");
        var merged = lines.GroupBy(l => l.ProductId).Select(g => new CartLineInput(g.Key, g.Sum(l => l.Qty))).ToList();
        return merged.Any(l => l.Qty > MaxQty) ? ([], $"Each quantity must be between 1 and {MaxQty}") : (merged, null);
    }

    // ---------- access ----------

    /// <summary>A pharmacy account orders for its own pharmacy. Staff with the permission order for the pharmacy named in the request, inside their scope.</summary>
    private async Task<AdminResult<PharmacyRef>> ResolvePharmacyAsync(Guid? requested, OrderCaller who, CancellationToken ct, bool requireActive = true)
    {
        var own = await store.GetPharmacyForUserAsync(who.UserId, ct);
        PharmacyRef? pharmacy;
        if (requested is { } id && id != own?.Id)
        {
            if (!who.CanPlaceForPharmacy) return AdminResult<PharmacyRef>.Fail(AdminError.Forbidden, "You cannot order for another pharmacy");
            pharmacy = await store.GetPharmacyAsync(id, ct);
            if (pharmacy is null) return AdminResult<PharmacyRef>.Fail(AdminError.NotFound, "Pharmacy not found");
            if (!InScope(pharmacy, who)) return AdminResult<PharmacyRef>.Fail(AdminError.Forbidden, "This pharmacy is outside your scope");
        }
        else
        {
            pharmacy = own;
            if (pharmacy is null) return AdminResult<PharmacyRef>.Fail(AdminError.Forbidden, "Only a pharmacy account can order for itself; name a pharmacy to order on its behalf");
        }
        return pharmacy.Active || !requireActive ? AdminResult<PharmacyRef>.Ok(pharmacy) : AdminResult<PharmacyRef>.Fail(AdminError.Invalid, "This pharmacy is not active");
    }

    private static bool InScope(PharmacyRef p, OrderCaller who) => OrderDeskService.InScope(p.AreaId, who.Scopes);

    /// <summary>Own pharmacy, or staff with the permission and the scope. Not-found style answers are used so ids of other pharmacies are not revealed.</summary>
    private async Task<AdminResult<PharmacyRef>> CanAccessPharmacyAsync(Guid pharmacyId, OrderCaller who, CancellationToken ct)
    {
        var own = await store.GetPharmacyForUserAsync(who.UserId, ct);
        if (own?.Id == pharmacyId) return AdminResult<PharmacyRef>.Ok(own);
        if (!who.CanPlaceForPharmacy) return AdminResult<PharmacyRef>.Fail(AdminError.NotFound, "Not found");
        var p = await store.GetPharmacyAsync(pharmacyId, ct);
        return p is not null && InScope(p, who) ? AdminResult<PharmacyRef>.Ok(p) : AdminResult<PharmacyRef>.Fail(AdminError.NotFound, "Not found");
    }

    public async Task<AdminResult<IReadOnlyList<Order>>> GetAsync(Guid id, OrderCaller who, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(id, ct);
        if (order is null || !(await CanAccessPharmacyAsync(order.PharmacyId, who, ct)).Succeeded)
            return AdminResult<IReadOnlyList<Order>>.Fail(AdminError.NotFound, "Order not found");
        var all = new List<Order> { order };
        all.AddRange(await store.GetChildOrdersAsync(order.Id, ct));
        return AdminResult<IReadOnlyList<Order>>.Ok(all);
    }

    // ---------- tracking and cancelling ----------

    public const int MaxPage = 100, MaxReason = 500;

    /// <summary>The pharmacy's orders, newest first. Staff with the permission name the pharmacy.</summary>
    public async Task<AdminResult<OrderPage>> ListAsync(Guid? pharmacyId, string? status, int? skip, int? take, OrderCaller who, CancellationToken ct = default)
    {
        if (status is not null && !OrderStatus.All.Contains(status)) return AdminResult<OrderPage>.Fail(AdminError.Invalid, "Unknown status");
        var p = await ResolvePharmacyAsync(pharmacyId, who, ct, requireActive: false);
        if (!p.Succeeded) return AdminResult<OrderPage>.Fail(p.Error!.Value, p.Message!);
        var (items, total) = await store.ListOrdersAsync(p.Value!.Id, status, Math.Max(0, skip ?? 0), Math.Clamp(take ?? 20, 1, MaxPage), ct);
        return AdminResult<OrderPage>.Ok(new OrderPage(items, total));
    }

    public async Task<AdminResult<IReadOnlyList<TimelineEntry>>> TimelineAsync(Guid id, OrderCaller who, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(id, ct);
        var access = order is null ? null : await CanAccessPharmacyAsync(order.PharmacyId, who, ct);
        if (order is null || access is not { Succeeded: true })
            return AdminResult<IReadOnlyList<TimelineEntry>>.Fail(AdminError.NotFound, "Order not found");
        var rows = await store.GetTimelineAsync(id, ct);
        var pharmacyUser = (await store.GetPharmacyAsync(order.PharmacyId, ct))?.UserId;
        return AdminResult<IReadOnlyList<TimelineEntry>>.Ok(rows.Select(r => new TimelineEntry(r.FromStatus, r.ToStatus, r.At, r.ChangedBy is not null && r.ChangedBy == pharmacyUser, r.Reason)).ToList());
    }

    /// <summary>Cancels one order, only while it is pre-order, requested or awaiting. Its held stock is released and the pharmacy is told if someone else cancelled it.</summary>
    public async Task<AdminResult<Order>> CancelAsync(Guid id, CancelOrderRequest r, OrderCaller who, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(id, ct);
        if (order is null || !(await CanAccessPharmacyAsync(order.PharmacyId, who, ct)).Succeeded) return AdminResult<Order>.Fail(AdminError.NotFound, "Order not found");
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim();
        if ((reason?.Length ?? 0) > MaxReason) return AdminResult<Order>.Fail(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        if (!OrderStateMachine.CanCancel(order.Status))
            return AdminResult<Order>.Fail(AdminError.Conflict, "An order can only be cancelled before it is accepted");
        if (!await store.TransitionAsync(id, order.Status, OrderStatus.Cancelled, who.UserId, reason, ct))
            return AdminResult<Order>.Fail(AdminError.Conflict, "The order changed while you were cancelling it. Refresh and check its status");

        // what follows must never undo the cancellation: the order is already cancelled
        try { await reservation.ReleaseAsync(id, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        try { await events.PublishAsync(new OrderStatusChanged(id, order.OrderNo, order.PharmacyId, order.Status, OrderStatus.Cancelled, who.UserId, reason), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return AdminResult<Order>.Ok((await store.GetOrderAsync(id, ct))!);
    }

    // ---------- reorder ----------

    /// <summary>Turns an earlier order into a cart at today's prices. Products that were deactivated since are listed as unavailable, not silently dropped.</summary>
    public async Task<AdminResult<CartView>> ReorderAsync(Guid orderId, OrderCaller who, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(orderId, ct);
        if (order is null || !(await CanAccessPharmacyAsync(order.PharmacyId, who, ct)).Succeeded)
            return AdminResult<CartView>.Fail(AdminError.NotFound, "Order not found");
        var lines = order.Lines.Select(l => new SavedCartLine(l.ProductId, l.QtyRequested)).ToList();
        // a split order is reordered as the whole of what the pharmacy asked for
        foreach (var child in await store.GetChildOrdersAsync(order.Id, ct))
            lines.AddRange(child.Lines.Select(l => new SavedCartLine(l.ProductId, l.QtyRequested)));
        var merged = lines.GroupBy(l => l.ProductId).Select(g => new SavedCartLine(g.Key, Math.Min(MaxQty, g.Sum(l => l.Qty)))).ToList();
        return AdminResult<CartView>.Ok(await ViewAsync(null, null, merged, ct));
    }

    private async Task<CartView> ViewAsync(Guid? id, string? name, IReadOnlyList<SavedCartLine> lines, CancellationToken ct)
    {
        var ids = lines.Select(l => l.ProductId).ToList();
        var products = (await store.GetProductsAsync(ids, ct)).ToDictionary(p => p.Id);
        var levels = await stock.GetAvailableAsync(ids, ct);
        var views = new List<CartLineView>();
        var gone = new List<Guid>();
        foreach (var l in lines)
        {
            if (!products.TryGetValue(l.ProductId, out var p) || !p.Active) { gone.Add(l.ProductId); continue; }
            int? level = levels.TryGetValue(p.Id, out var n) ? n : null;
            views.Add(new CartLineView(p.Id, l.Qty, p.Code, p.NameEn, p.NameAr, p.PharmacyPrice, PriceEngine.Round(p.PharmacyPrice * (100 - p.ProductDiscountPct) / 100m),
                CatalogService.IsPreOrder(p.AvailabilityOverride, level)));
        }
        return new CartView(id, name, views, gone);
    }

    // ---------- saved carts ----------

    public async Task<AdminResult<IReadOnlyList<SavedCart>>> ListCartsAsync(Guid? pharmacyId, OrderCaller who, CancellationToken ct = default)
    {
        var p = await ResolvePharmacyAsync(pharmacyId, who, ct);
        return p.Succeeded ? AdminResult<IReadOnlyList<SavedCart>>.Ok(await store.ListCartsAsync(p.Value!.Id, ct)) : AdminResult<IReadOnlyList<SavedCart>>.Fail(p.Error!.Value, p.Message!);
    }

    public async Task<AdminResult<CartView>> GetCartAsync(Guid id, OrderCaller who, CancellationToken ct = default)
    {
        var cart = await store.GetCartAsync(id, ct);
        if (cart is null || !(await CanAccessPharmacyAsync(cart.PharmacyId, who, ct)).Succeeded) return AdminResult<CartView>.Fail(AdminError.NotFound, "Saved cart not found");
        return AdminResult<CartView>.Ok(await ViewAsync(cart.Id, cart.Name, cart.Lines, ct));
    }

    public async Task<AdminResult<CartView>> CreateCartAsync(SavedCartInput input, OrderCaller who, CancellationToken ct = default)
    {
        var p = await ResolvePharmacyAsync(input.PharmacyId, who, ct);
        if (!p.Succeeded) return AdminResult<CartView>.Fail(p.Error!.Value, p.Message!);
        var valid = Validate(input);
        if (valid.Error is not null) return AdminResult<CartView>.Fail(AdminError.Invalid, valid.Error);
        if ((await store.ListCartsAsync(p.Value!.Id, ct)).Count >= MaxSavedCarts) return AdminResult<CartView>.Fail(AdminError.Invalid, $"At most {MaxSavedCarts} saved carts are allowed");
        if (await store.CartNameTakenAsync(p.Value.Id, valid.Name!, null, ct)) return AdminResult<CartView>.Fail(AdminError.Conflict, "A saved cart with this name already exists");
        var id = await store.CreateCartAsync(p.Value.Id, valid.Name!, who.UserId, valid.Lines, ct);
        return AdminResult<CartView>.Ok(await ViewAsync(id, valid.Name, valid.Lines, ct));
    }

    public async Task<AdminResult<CartView>> UpdateCartAsync(Guid id, SavedCartInput input, OrderCaller who, CancellationToken ct = default)
    {
        var cart = await store.GetCartAsync(id, ct);
        if (cart is null || !(await CanAccessPharmacyAsync(cart.PharmacyId, who, ct)).Succeeded) return AdminResult<CartView>.Fail(AdminError.NotFound, "Saved cart not found");
        var valid = Validate(input);
        if (valid.Error is not null) return AdminResult<CartView>.Fail(AdminError.Invalid, valid.Error);
        if (await store.CartNameTakenAsync(cart.PharmacyId, valid.Name!, id, ct)) return AdminResult<CartView>.Fail(AdminError.Conflict, "A saved cart with this name already exists");
        await store.UpdateCartAsync(id, valid.Name!, valid.Lines, ct);
        return AdminResult<CartView>.Ok(await ViewAsync(id, valid.Name, valid.Lines, ct));
    }

    public async Task<AdminResult<bool>> DeleteCartAsync(Guid id, OrderCaller who, CancellationToken ct = default)
    {
        var cart = await store.GetCartAsync(id, ct);
        if (cart is null || !(await CanAccessPharmacyAsync(cart.PharmacyId, who, ct)).Succeeded) return AdminResult<bool>.Fail(AdminError.NotFound, "Saved cart not found");
        await store.DeleteCartAsync(id, ct);
        return AdminResult<bool>.Ok(true);
    }

    private static (string? Name, IReadOnlyList<SavedCartLine> Lines, string? Error) Validate(SavedCartInput input)
    {
        var name = (input.Name ?? "").Trim();
        if (name.Length == 0 || name.Length > MaxCartName) return (null, [], $"The name is required ({MaxCartName} characters at most)");
        var cart = NormaliseLines(input.Lines);
        return cart.Error is not null ? (null, [], cart.Error) : (name, cart.Lines.Select(l => new SavedCartLine(l.ProductId, l.Qty)).ToList(), null);
    }
}
