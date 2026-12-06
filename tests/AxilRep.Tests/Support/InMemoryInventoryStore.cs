using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;

namespace AxilRep.Tests.Support;

/// <summary>Stock in memory with the same rules as the database: batches, a movement log, holds per order and free = on hand - held.</summary>
public sealed class InMemoryInventoryStore : IInventoryStore
{
    public sealed class Batch { public Guid Id = Guid.NewGuid(); public Guid ProductId; public string No = ""; public DateOnly Expiry; public int Units; }
    public List<Batch> Batches { get; } = [];
    public HashSet<Guid> KnownProducts { get; } = [];
    public Dictionary<Guid, int> Holds { get; } = [];                       // key: order id ^ product id is not needed; see HeldBy
    public Dictionary<(Guid Order, Guid Product), int> HeldBy { get; } = [];
    public List<(Guid BatchId, string Type, int Units, string? Note)> Log { get; } = [];
    public List<Guid> PreorderIds { get; } = [];
    public Dictionary<Guid, int> Mins { get; } = [];

    private int OnHand(Guid p) => Batches.Where(b => b.ProductId == p).Sum(b => b.Units);
    private int Held(Guid p) => HeldBy.Where(h => h.Key.Product == p).Sum(h => h.Value);
    private int Free(Guid p) => OnHand(p) - Held(p);
    private StockBatchView View(Batch b) => new(b.Id, b.ProductId, b.No, b.Expiry, b.Units, b.Expiry < DateOnly.FromDateTime(DateTime.UtcNow));

    public Task<StockLevelPage> ListLevelsAsync(string? search, bool lowOnly, int skip, int take, CancellationToken ct = default) =>
        Task.FromResult(new StockLevelPage(KnownProducts.Select(Level).Where(l => !lowOnly || l.Low).Skip(skip).Take(take).ToList(), KnownProducts.Count));
    private StockLevel Level(Guid p) => new(p, "P", "Product", "منتج", OnHand(p), Held(p), Free(p), Mins.TryGetValue(p, out var m) ? m : null, Mins.TryGetValue(p, out var mm) && Free(p) <= mm);
    public Task<StockLevel?> GetLevelAsync(Guid productId, CancellationToken ct = default) => Task.FromResult(KnownProducts.Contains(productId) ? Level(productId) : null);
    public Task<IReadOnlyList<StockBatchView>> ListBatchesAsync(Guid productId, bool includeEmpty, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StockBatchView>>(Batches.Where(b => b.ProductId == productId && (includeEmpty || b.Units > 0)).OrderBy(b => b.Expiry).Select(View).ToList());
    public Task<StockBatchView?> GetBatchAsync(Guid batchId, CancellationToken ct = default) => Task.FromResult(Batches.Where(b => b.Id == batchId).Select(View).Cast<StockBatchView?>().FirstOrDefault());
    public Task<StockMovementPage> ListMovementsAsync(Guid? productId, Guid? batchId, int skip, int take, CancellationToken ct = default) =>
        Task.FromResult(new StockMovementPage([], Log.Count));

    public Task<ReceiveResult> ReceiveAsync(Guid productId, string batchNo, DateOnly expiry, int units, Guid? userId, string? note, CancellationToken ct = default)
    {
        if (!KnownProducts.Contains(productId)) return Task.FromResult(new ReceiveResult(ReceiveOutcome.ProductNotFound, null));
        var b = Batches.FirstOrDefault(x => x.ProductId == productId && x.No == batchNo);
        if (b is not null && b.Expiry != expiry) return Task.FromResult(new ReceiveResult(ReceiveOutcome.ExpiryMismatch, null));
        if (b is null) Batches.Add(b = new Batch { ProductId = productId, No = batchNo, Expiry = expiry });
        b.Units += units; Log.Add((b.Id, MovementType.Receipt, units, note));
        return Task.FromResult(new ReceiveResult(ReceiveOutcome.Ok, b.Id));
    }

    public Task<MoveOutcome> WriteOffAsync(Guid batchId, int units, Guid? userId, string? note, CancellationToken ct = default)
    {
        var b = Batches.FirstOrDefault(x => x.Id == batchId);
        if (b is null) return Task.FromResult(MoveOutcome.NotFound);
        if (units > b.Units) return Task.FromResult(MoveOutcome.WouldGoNegative);
        if (units > Free(b.ProductId)) return Task.FromResult(MoveOutcome.NotEnoughFree);
        b.Units -= units; Log.Add((b.Id, MovementType.WriteOff, -units, note));
        return Task.FromResult(MoveOutcome.Ok);
    }

    public Task<MoveOutcome> CountAsync(Guid batchId, int newUnits, Guid? userId, string? note, CancellationToken ct = default)
    {
        var b = Batches.FirstOrDefault(x => x.Id == batchId);
        if (b is null) return Task.FromResult(MoveOutcome.NotFound);
        if (newUnits != b.Units) { Log.Add((b.Id, MovementType.Adjustment, newUnits - b.Units, note)); b.Units = newUnits; }
        return Task.FromResult(MoveOutcome.Ok);
    }

    public Task<MoveOutcome> ReturnInAsync(Guid batchId, int units, Guid? userId, string refType, Guid refId, string? note, CancellationToken ct = default)
    {
        var b = Batches.FirstOrDefault(x => x.Id == batchId);
        if (b is null) return Task.FromResult(MoveOutcome.NotFound);
        b.Units += units; Log.Add((b.Id, MovementType.ReturnIn, units, note));
        return Task.FromResult(MoveOutcome.Ok);
    }

    public Task<bool> SetMinLevelAsync(Guid productId, int minUnits, Guid? userId, CancellationToken ct = default)
    {
        if (!KnownProducts.Contains(productId)) return Task.FromResult(false);
        Mins[productId] = minUnits; return Task.FromResult(true);
    }

    public Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(productIds.Distinct().ToDictionary(p => p, p => Math.Max(Free(p), 0)));

    public Task<IReadOnlyList<ReservationLine>> ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default)
    {
        var held = new List<ReservationLine>();
        foreach (var l in lines)
        {
            HeldBy.Remove((orderId, l.ProductId));
            var take = Math.Min(l.Qty, Math.Max(Free(l.ProductId), 0));
            if (take > 0) { HeldBy[(orderId, l.ProductId)] = take; held.Add(new ReservationLine(l.ProductId, take)); }
        }
        return Task.FromResult<IReadOnlyList<ReservationLine>>(held);
    }

    public Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default)
    {
        foreach (var k in HeldBy.Keys.Where(k => k.Order == orderId).ToList())
        {
            var now = Math.Min(lines.Where(l => l.ProductId == k.Product).Sum(l => l.Qty), HeldBy[k]);
            if (now <= 0) HeldBy.Remove(k); else HeldBy[k] = now;
        }
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(Guid orderId, CancellationToken ct = default)
    {
        foreach (var k in HeldBy.Keys.Where(k => k.Order == orderId).ToList()) HeldBy.Remove(k);
        return Task.CompletedTask;
    }

    public Task<IssueResult> IssueAsync(Guid orderId, Guid? userId, CancellationToken ct = default)
    {
        var issued = new List<ReservationLine>(); var short_ = new List<ReservationLine>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var k in HeldBy.Keys.Where(k => k.Order == orderId).ToList())
        {
            var left = HeldBy[k];
            foreach (var b in Batches.Where(b => b.ProductId == k.Product && b.Units > 0 && b.Expiry >= today).OrderBy(b => b.Expiry))
            {
                var t = Math.Min(left, b.Units); b.Units -= t; left -= t; Log.Add((b.Id, MovementType.Issue, -t, null));
                if (left == 0) break;
            }
            if (left < HeldBy[k]) issued.Add(new ReservationLine(k.Product, HeldBy[k] - left));
            if (left == 0) HeldBy.Remove(k); else { short_.Add(new ReservationLine(k.Product, left)); HeldBy[k] = left; }
        }
        return Task.FromResult(new IssueResult(issued, short_));
    }

    public Task<IReadOnlyList<Guid>> ListPreordersWithProductAsync(Guid productId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(PreorderIds.ToList());
}
