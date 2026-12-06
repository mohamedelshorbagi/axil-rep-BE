using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;

namespace AxilRep.Tests.Support;

public sealed class InMemoryOrderStore : IOrderStore
{
    public List<PharmacyRef> Pharmacies { get; } = [];
    public Dictionary<Guid, Guid> PharmacyByUser { get; } = [];
    public List<Product> Products { get; } = [];
    public List<NewOrder> Placed { get; } = [];
    public List<SavedCart> Carts { get; } = [];

    public Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.FirstOrDefault(p => p.Id == id));
    public Task<PharmacyRef?> GetPharmacyForUserAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(PharmacyByUser.TryGetValue(userId, out var id) ? Pharmacies.FirstOrDefault(p => p.Id == id) : null);
    public Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Product>>(Products.Where(p => ids.Contains(p.Id)).ToList());

    public Task<bool> PlaceAsync(IReadOnlyList<NewOrder> orders, CancellationToken ct = default)
    {
        if (Placed.Any(p => orders.Any(o => o.Id == p.Id))) return Task.FromResult(false);
        Placed.AddRange(orders);
        return Task.FromResult(true);
    }

    public Task<Order?> GetOrderAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Placed.Where(o => o.Id == id).Select(ToOrder).FirstOrDefault());
    public Task<IReadOnlyList<Order>> GetChildOrdersAsync(Guid parentId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Order>>(Placed.Where(o => o.ParentOrderId == parentId).Select(ToOrder).ToList());

    private Order ToOrder(NewOrder o) => new(o.Id, Placed.IndexOf(o) + 1, o.PharmacyId, o.Status, o.PaymentMethod, o.Note, o.ParentOrderId, o.PlacedByRep,
        o.Price.Gross, o.Price.ProductDiscount, o.Price.CashDiscountPct, o.Price.CashDiscount, 0m, o.Price.PointsUsed, o.Price.PointsValue, o.Price.Net, DateTimeOffset.UtcNow,
        o.Price.Lines.Select(l => new OrderLineView(l.ProductId, l.Code, l.NameEn, l.NameAr, l.Qty, null, l.UnitPrice, l.ProductDiscountPct, l.UnitNetPrice)).ToList());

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
    public Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) { Calls.Add((orderId, lines)); return Task.CompletedTask; }
}
