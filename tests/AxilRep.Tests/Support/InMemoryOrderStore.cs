using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;

namespace AxilRep.Tests.Support;

public sealed class InMemoryOrderStore : IOrderStore, ISpecialDiscountStore
{
    public List<PharmacyRef> Pharmacies { get; } = [];
    public Dictionary<Guid, Guid> PharmacyByUser { get; } = [];
    public List<Product> Products { get; } = [];
    public List<NewOrder> Placed { get; } = [];
    public List<SavedCart> Carts { get; } = [];
    public List<(Guid OrderId, TimelineRow Row)> History { get; } = [];
    public Dictionary<Guid, DateTimeOffset> Created { get; } = [];
    public Dictionary<Guid, string?> CancelReasons { get; } = [];
    /// <summary>Simulates another user moving the order between the read and the update.</summary>
    public bool LoseNextTransition { get; set; }
    public (Guid? UserId, string Locale)? Recipient { get; set; }
    public Dictionary<Guid, Dictionary<Guid, int>> Accepted { get; } = [];
    public Dictionary<Guid, OrderTotals> Totals { get; } = [];
    public Dictionary<Guid, string?> RejectReasons { get; } = [];
    /// <summary>Simulates someone moving the order between the desk's read and its quantity save.</summary>
    public bool LoseNextSave { get; set; }
    public string? PharmacyPhone { get; set; }
    public Dictionary<Guid, decimal> SpecialAmounts { get; } = [];
    public Dictionary<Guid, SdRow> Requests { get; } = [];
    public sealed record SdRow(Guid Id, string Status, string? Note, DateTimeOffset At, string? Kind, decimal? Value, string? RejectReason, DateTimeOffset? DecidedAt, Guid? DecidedBy, Guid RequestedBy);
    /// <summary>Simulates the order moving between the manager's read and the decision.</summary>
    public bool LoseNextDecision { get; set; }

    public Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.FirstOrDefault(p => p.Id == id));
    public Task<PharmacyRef?> GetPharmacyForUserAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(PharmacyByUser.TryGetValue(userId, out var id) ? Pharmacies.FirstOrDefault(p => p.Id == id) : null);
    public Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Product>>(Products.Where(p => ids.Contains(p.Id)).ToList());

    public Task<bool> PlaceAsync(IReadOnlyList<NewOrder> orders, CancellationToken ct = default)
    {
        if (Placed.Any(p => orders.Any(o => o.Id == p.Id))) return Task.FromResult(false);
        foreach (var o in orders)
        {
            Placed.Add(o);
            Created[o.Id] = DateTimeOffset.UtcNow.AddSeconds(Placed.Count);
            History.Add((o.Id, new TimelineRow(null, o.Status, Created[o.Id], o.PlacedBy, null)));
        }
        return Task.FromResult(true);
    }

    public Task<Order?> GetOrderAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Placed.Where(o => o.Id == id).Select(ToOrder).FirstOrDefault());
    public Task<IReadOnlyList<Order>> GetChildOrdersAsync(Guid parentId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Order>>(Placed.Where(o => o.ParentOrderId == parentId).Select(ToOrder).ToList());

    private Order ToOrder(NewOrder o)
    {
        var t = Totals.TryGetValue(o.Id, out var x) ? x : new OrderTotals(o.Price.Gross, o.Price.ProductDiscount, o.Price.CashDiscount, o.Price.Net);
        Accepted.TryGetValue(o.Id, out var acc);
        return new Order(o.Id, Placed.IndexOf(o) + 1, o.PharmacyId, o.Status, o.PaymentMethod, o.Note, o.ParentOrderId, o.PlacedByRep,
            t.Gross, t.ProductDiscount, o.Price.CashDiscountPct, t.CashDiscount, SpecialAmounts.TryGetValue(o.Id, out var sa) ? sa : 0m, o.Price.PointsUsed, o.Price.PointsValue, t.Net, Created[o.Id],
            o.Price.Lines.Select(l => new OrderLineView(l.ProductId, l.Code, l.NameEn, l.NameAr, l.Qty, acc is not null && acc.TryGetValue(l.ProductId, out var q) ? q : null, l.UnitPrice, l.ProductDiscountPct, l.UnitNetPrice)).ToList());
    }

    public Task<(IReadOnlyList<DeskOrderSummary> Items, int Total)> ListDeskAsync(DeskQuery q, CancellationToken ct = default)
    {
        var rows = Placed.Select(o => (o, p: Pharmacies.First(p => p.Id == o.PharmacyId)))
            .Where(x => (q.Areas is null || (x.p.AreaId is { } a && q.Areas.Contains(a))) && (q.Status is null || x.o.Status == q.Status) && (q.PharmacyId is null || x.o.PharmacyId == q.PharmacyId)
                        && (q.AreaId is null || x.p.AreaId == q.AreaId) && (q.OrderNo is null || Placed.IndexOf(x.o) + 1 == q.OrderNo)).ToList();
        var queue = q.Status is OrderStatus.Requested or OrderStatus.Awaiting;
        var ordered = queue ? rows.OrderBy(x => Created[x.o.Id]) : rows.OrderByDescending(x => Created[x.o.Id]);
        IReadOnlyList<DeskOrderSummary> page = ordered.Skip(q.Skip).Take(q.Take)
            .Select(x => new DeskOrderSummary(x.o.Id, Placed.IndexOf(x.o) + 1, x.o.Status, x.o.PaymentMethod, Totals.TryGetValue(x.o.Id, out var t) ? t.Net : x.o.Price.Net, Created[x.o.Id], x.o.ParentOrderId, x.o.PlacedByRep, x.o.Price.Lines.Count, x.p.Id, x.p.Name, x.p.AreaId)).ToList();
        return Task.FromResult((page, rows.Count));
    }

    public Task<bool> SaveQuantitiesAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals totals, CancellationToken ct = default)
    {
        var i = Placed.FindIndex(o => o.Id == orderId);
        if (LoseNextSave) { LoseNextSave = false; Placed[i] = Placed[i] with { Status = OrderStatus.Cancelled }; return Task.FromResult(false); }
        if (i < 0 || Placed[i].Status != expectedStatus) return Task.FromResult(false);
        Accepted[orderId] = new Dictionary<Guid, int>(accepted);
        Totals[orderId] = totals;
        return Task.FromResult(true);
    }

    public Task<(IReadOnlyList<OrderSummary> Items, int Total)> ListOrdersAsync(Guid pharmacyId, string? status, int skip, int take, CancellationToken ct = default)
    {
        var all = Placed.Where(o => o.PharmacyId == pharmacyId && (status is null || o.Status == status)).OrderByDescending(o => Created[o.Id]).ToList();
        IReadOnlyList<OrderSummary> page = all.Skip(skip).Take(take)
            .Select(o => new OrderSummary(o.Id, Placed.IndexOf(o) + 1, o.Status, o.PaymentMethod, o.Price.Net, Created[o.Id], o.ParentOrderId, o.PlacedByRep, o.Price.Lines.Count)).ToList();
        return Task.FromResult((page, all.Count));
    }

    public Task<IReadOnlyList<TimelineRow>> GetTimelineAsync(Guid orderId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TimelineRow>>(History.Where(h => h.OrderId == orderId).Select(h => h.Row).OrderBy(r => r.At).ToList());

    public Task<bool> TransitionAsync(Guid orderId, string from, string to, Guid? changedBy, string? reason, CancellationToken ct = default, bool fillAccepted = false)
    {
        var i = Placed.FindIndex(o => o.Id == orderId);
        if (LoseNextTransition) { LoseNextTransition = false; Placed[i] = Placed[i] with { Status = OrderStatus.Accepted }; return Task.FromResult(false); }
        if (i < 0 || Placed[i].Status != from) return Task.FromResult(false);
        if (!OrderStateMachine.CanMove(from, to)) throw new InvalidOperationException("The database trigger would refuse this move");
        Placed[i] = Placed[i] with { Status = to };
        if (to == OrderStatus.Cancelled) CancelReasons[orderId] = reason;
        if (to == OrderStatus.Rejected) RejectReasons[orderId] = reason;
        if (fillAccepted)
        {
            var lines = Placed[i].Price.Lines;
            var have = Accepted.TryGetValue(orderId, out var a) ? a : (Accepted[orderId] = []);
            foreach (var l in lines) have.TryAdd(l.ProductId, l.Qty);
        }
        History.Add((orderId, new TimelineRow(from, to, DateTimeOffset.UtcNow.AddMinutes(5), changedBy, reason)));
        return Task.FromResult(true);
    }

    public Task<string?> GetPharmacyPhoneAsync(Guid pharmacyId, CancellationToken ct = default) => Task.FromResult(PharmacyPhone);

    // ---------- special discount ----------

    private SpecialDiscountRequest ToRequest(Guid orderId, SdRow r) =>
        new(r.Id, orderId, r.Status, r.Note, r.At, r.Kind, r.Value, r.Status == SpecialDiscountStatus.Approved ? SpecialAmounts.GetValueOrDefault(orderId) : null, r.RejectReason, r.DecidedAt);

    Task<SpecialDiscountRequest?> ISpecialDiscountStore.GetAsync(Guid orderId, CancellationToken ct) =>
        Task.FromResult(Requests.TryGetValue(orderId, out var r) ? ToRequest(orderId, r) : null);

    Task<(IReadOnlyList<SpecialDiscountQueueItem> Items, int Total)> ISpecialDiscountStore.ListAsync(string? status, IReadOnlyList<Guid>? areas, int skip, int take, CancellationToken ct)
    {
        var rows = Requests.Select(kv => (Id: kv.Key, R: kv.Value, O: Placed.First(o => o.Id == kv.Key), P: Pharmacies.First(p => p.Id == Placed.First(o => o.Id == kv.Key).PharmacyId)))
            .Where(x => (areas is null || (x.P.AreaId is { } a && areas.Contains(a))) && (status is null || x.R.Status == status)
                        && (x.R.Status != SpecialDiscountStatus.Pending || x.O.Status == OrderStatus.Awaiting))
            .OrderBy(x => x.R.Status == SpecialDiscountStatus.Pending ? 0 : 1).ThenBy(x => x.R.At).ToList();
        IReadOnlyList<SpecialDiscountQueueItem> page = rows.Skip(skip).Take(take)
            .Select(x => new SpecialDiscountQueueItem(x.Id, Placed.IndexOf(x.O) + 1, x.O.Status, x.R.Status, x.P.Name, x.P.AreaId, Totals.TryGetValue(x.Id, out var t) ? t.Net : x.O.Price.Net, x.R.Note, x.R.At)).ToList();
        return Task.FromResult((page, rows.Count));
    }

    Task<AskOutcome> ISpecialDiscountStore.CreateAsync(Guid orderId, Guid requestedBy, string? note, CancellationToken ct)
    {
        var i = Placed.FindIndex(o => o.Id == orderId);
        if (i < 0 || Placed[i].Status != OrderStatus.Requested) return Task.FromResult(AskOutcome.OrderMoved);
        if (Requests.ContainsKey(orderId)) return Task.FromResult(AskOutcome.AlreadyAsked);
        Placed[i] = Placed[i] with { Status = OrderStatus.Awaiting };
        Requests[orderId] = new SdRow(Guid.NewGuid(), SpecialDiscountStatus.Pending, note, DateTimeOffset.UtcNow, null, null, null, null, null, requestedBy);
        History.Add((orderId, new TimelineRow(OrderStatus.Requested, OrderStatus.Awaiting, DateTimeOffset.UtcNow.AddMinutes(1), requestedBy, "Special discount requested")));
        return Task.FromResult(AskOutcome.Created);
    }

    Task<bool> ISpecialDiscountStore.DecideAsync(SpecialDiscountDecision d, CancellationToken ct)
    {
        var i = Placed.FindIndex(o => o.Id == d.OrderId);
        if (LoseNextDecision) { LoseNextDecision = false; Placed[i] = Placed[i] with { Status = OrderStatus.Cancelled }; return Task.FromResult(false); }
        if (i < 0 || !Requests.TryGetValue(d.OrderId, out var r) || r.Status != SpecialDiscountStatus.Pending || Placed[i].Status != OrderStatus.Awaiting) return Task.FromResult(false);
        Requests[d.OrderId] = r with
        {
            Status = d.Approved ? SpecialDiscountStatus.Approved : SpecialDiscountStatus.Rejected, Kind = d.Kind, Value = d.Value, RejectReason = d.RejectReason,
            DecidedAt = DateTimeOffset.UtcNow, DecidedBy = d.DecidedBy
        };
        SpecialAmounts[d.OrderId] = d.Amount;
        var t = Totals.TryGetValue(d.OrderId, out var x) ? x : new OrderTotals(Placed[i].Price.Gross, Placed[i].Price.ProductDiscount, Placed[i].Price.CashDiscount, Placed[i].Price.Net);
        Totals[d.OrderId] = t with { Net = d.NewNet };
        Placed[i] = Placed[i] with { Status = OrderStatus.Requested };
        History.Add((d.OrderId, new TimelineRow(OrderStatus.Awaiting, OrderStatus.Requested, DateTimeOffset.UtcNow.AddMinutes(2), d.DecidedBy, d.Approved ? "Special discount approved" : $"Special discount rejected: {d.RejectReason}")));
        return Task.FromResult(true);
    }

    public Task<(Guid? UserId, string Locale)?> GetPharmacyRecipientAsync(Guid pharmacyId, CancellationToken ct = default) => Task.FromResult(Recipient);

    public Task<IReadOnlyList<SavedCart>> ListCartsAsync(Guid pharmacyId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SavedCart>>(Carts.Where(c => c.PharmacyId == pharmacyId).ToList());
    public Task<SavedCart?> GetCartAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Carts.FirstOrDefault(c => c.Id == id));
    public Task<bool> CartNameTakenAsync(Guid pharmacyId, string name, Guid? exceptId, CancellationToken ct = default) =>
        Task.FromResult(Carts.Any(c => c.PharmacyId == pharmacyId && c.Id != exceptId && string.Equals(c.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)));
    public Task<Guid> CreateCartAsync(Guid pharmacyId, string name, Guid? createdBy, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        Carts.Add(new SavedCart(id, pharmacyId, name, lines, DateTimeOffset.UtcNow));
        return Task.FromResult(id);
    }
    public Task UpdateCartAsync(Guid id, string name, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default)
    {
        var i = Carts.FindIndex(c => c.Id == id);
        Carts[i] = Carts[i] with { Name = name, Lines = lines, UpdatedAt = DateTimeOffset.UtcNow };
        return Task.CompletedTask;
    }
    public Task DeleteCartAsync(Guid id, CancellationToken ct = default) { Carts.RemoveAll(c => c.Id == id); return Task.CompletedTask; }
}

public sealed class FakePoints : IPointsBalance
{
    public int Available { get; set; }
    public Task<int> GetAvailableAsync(Guid pharmacyId, CancellationToken ct = default) => Task.FromResult(Available);
}

public sealed class RecordingReservation : IStockReservation
{
    public List<(Guid OrderId, IReadOnlyList<ReservationLine> Lines)> Calls { get; } = [];
    public List<Guid> Released { get; } = [];
    public List<(Guid OrderId, IReadOnlyList<ReservationLine> Lines)> Resized { get; } = [];
    public bool FailResize { get; set; }
    public Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default)
    {
        if (FailResize) throw new InvalidOperationException("inventory is down");
        Resized.Add((orderId, lines));
        return Task.CompletedTask;
    }
    public bool FailRelease { get; set; }
    public Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) { Calls.Add((orderId, lines)); return Task.CompletedTask; }
    public Task ReleaseAsync(Guid orderId, CancellationToken ct = default)
    {
        if (FailRelease) throw new InvalidOperationException("inventory is down");
        Released.Add(orderId);
        return Task.CompletedTask;
    }
}

public sealed class RecordingEvents : IOrderEvents
{
    public List<OrderStatusChanged> Published { get; } = [];
    public bool Fail { get; set; }
    public Task PublishAsync(OrderStatusChanged e, CancellationToken ct = default)
    {
        if (Fail) throw new InvalidOperationException("push is down");
        Published.Add(e);
        return Task.CompletedTask;
    }
}

public sealed class RecordingSpecialDiscountEvents : ISpecialDiscountEvents
{
    public List<(Order Order, bool Approved)> Decided { get; } = [];
    public bool Fail { get; set; }
    public Task DecidedAsync(Order order, bool approved, CancellationToken ct = default)
    {
        if (Fail) throw new InvalidOperationException("sms gateway down");
        Decided.Add((order, approved));
        return Task.CompletedTask;
    }
}
