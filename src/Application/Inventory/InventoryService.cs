using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Inventory;

/// <summary>
/// The warehouse's stock work: see stock, receive, count, write off, set minimum levels. Receiving stock also releases the pre-orders it now covers
/// (oldest first, a pre-order only when every one of its lines can be held).
/// </summary>
public sealed class InventoryService(IInventoryStore store, IOrderStore orders, IOrderEvents events, IAuditWriter audit)
{
    public const int MaxNote = 500, MaxUnits = 1_000_000, MaxBatchNo = 100, PageLimit = 100;

    public async Task<AdminResult<StockLevelPage>> ListAsync(string? search, bool lowOnly, int? skip, int? take, CancellationToken ct = default) =>
        AdminResult<StockLevelPage>.Ok(await store.ListLevelsAsync(string.IsNullOrWhiteSpace(search) ? null : search.Trim(), lowOnly, Math.Max(skip ?? 0, 0), Math.Clamp(take ?? 20, 1, PageLimit), ct));

    public async Task<AdminResult<StockLevel>> GetAsync(Guid productId, CancellationToken ct = default)
    {
        var level = await store.GetLevelAsync(productId, ct);
        return level is null ? AdminResult<StockLevel>.Fail(AdminError.NotFound, "Product not found") : AdminResult<StockLevel>.Ok(level);
    }

    public async Task<AdminResult<IReadOnlyList<StockBatchView>>> BatchesAsync(Guid productId, bool includeEmpty, CancellationToken ct = default)
    {
        if (await store.GetLevelAsync(productId, ct) is null) return AdminResult<IReadOnlyList<StockBatchView>>.Fail(AdminError.NotFound, "Product not found");
        return AdminResult<IReadOnlyList<StockBatchView>>.Ok(await store.ListBatchesAsync(productId, includeEmpty, ct));
    }

    public async Task<AdminResult<StockMovementPage>> MovementsAsync(Guid? productId, Guid? batchId, int? skip, int? take, CancellationToken ct = default) =>
        AdminResult<StockMovementPage>.Ok(await store.ListMovementsAsync(productId, batchId, Math.Max(skip ?? 0, 0), Math.Clamp(take ?? 20, 1, PageLimit), ct));

    public async Task<AdminResult<StockBatchView>> ReceiveAsync(ReceiveStockRequest r, Guid by, CancellationToken ct = default)
    {
        if (r.Units < 1 || r.Units > MaxUnits) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, $"Units must be between 1 and {MaxUnits}");
        var note = Note(r.Note);
        if (note.Error is not null) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, note.Error);
        var batchNo = r.BatchNo?.Trim();
        if (string.IsNullOrEmpty(batchNo) || batchNo.Length > MaxBatchNo) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, $"A batch number of up to {MaxBatchNo} characters is required");
        if (r.ExpiryDate is not { } expiry) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, "The expiry date is required");
        if (expiry < DateOnly.FromDateTime(DateTime.UtcNow)) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, "That batch has already expired");

        var result = await store.ReceiveAsync(r.ProductId, batchNo, expiry, r.Units, by, note.Value, ct);
        switch (result.Outcome)
        {
            case ReceiveOutcome.ProductNotFound: return AdminResult<StockBatchView>.Fail(AdminError.NotFound, "Product not found");
            case ReceiveOutcome.ExpiryMismatch: return AdminResult<StockBatchView>.Fail(AdminError.Conflict, "This batch number already exists with a different expiry date");
        }
        await TryAuditAsync(by, "stock.received", r.ProductId, $"{{\"batch\":\"{batchNo}\",\"units\":{r.Units}}}", ct);
        // pre-orders waiting for this product may be covered now; whatever happens there never undoes the receipt
        try { await ReleasePreordersAsync(r.ProductId, ct); } catch { /* the next receipt tries again */ }
        return AdminResult<StockBatchView>.Ok((await store.GetBatchAsync(result.BatchId!.Value, ct))!);
    }

    public async Task<AdminResult<StockBatchView>> CountAsync(CountStockRequest r, Guid by, CancellationToken ct = default)
    {
        if (r.NewUnits < 0 || r.NewUnits > MaxUnits) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, $"Units must be between 0 and {MaxUnits}");
        var note = Note(r.Note);
        if (note.Error is not null) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, note.Error);
        if (note.Value is null) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, "A note explaining the count is required");
        var batch = await store.GetBatchAsync(r.BatchId, ct);
        if (batch is null) return AdminResult<StockBatchView>.Fail(AdminError.NotFound, "Batch not found");
        var outcome = await store.CountAsync(r.BatchId, r.NewUnits, by, note.Value, ct);
        if (outcome == MoveOutcome.NotFound) return AdminResult<StockBatchView>.Fail(AdminError.NotFound, "Batch not found");
        await TryAuditAsync(by, "stock.counted", batch.ProductId, $"{{\"batch\":\"{batch.BatchNo}\",\"from\":{batch.Units},\"to\":{r.NewUnits}}}", ct);
        if (r.NewUnits > batch.Units) { try { await ReleasePreordersAsync(batch.ProductId, ct); } catch { /* see ReceiveAsync */ } }
        return AdminResult<StockBatchView>.Ok((await store.GetBatchAsync(r.BatchId, ct))!);
    }

    public async Task<AdminResult<StockBatchView>> WriteOffAsync(WriteOffRequest r, Guid by, CancellationToken ct = default)
    {
        if (r.Units < 1 || r.Units > MaxUnits) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, $"Units must be between 1 and {MaxUnits}");
        var note = Note(r.Note);
        if (note.Error is not null) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, note.Error);
        if (note.Value is null) return AdminResult<StockBatchView>.Fail(AdminError.Invalid, "A note explaining the write-off is required");
        var batch = await store.GetBatchAsync(r.BatchId, ct);
        if (batch is null) return AdminResult<StockBatchView>.Fail(AdminError.NotFound, "Batch not found");
        var outcome = await store.WriteOffAsync(r.BatchId, r.Units, by, note.Value, ct);
        switch (outcome)
        {
            case MoveOutcome.NotFound: return AdminResult<StockBatchView>.Fail(AdminError.NotFound, "Batch not found");
            case MoveOutcome.WouldGoNegative: return AdminResult<StockBatchView>.Fail(AdminError.Conflict, "The batch holds fewer units than that");
            case MoveOutcome.NotEnoughFree: return AdminResult<StockBatchView>.Fail(AdminError.Conflict, "Open orders hold that stock; only the free units can be written off");
        }
        await TryAuditAsync(by, "stock.written_off", batch.ProductId, $"{{\"batch\":\"{batch.BatchNo}\",\"units\":{r.Units}}}", ct);
        return AdminResult<StockBatchView>.Ok((await store.GetBatchAsync(r.BatchId, ct))!);
    }

    public async Task<AdminResult<StockLevel>> SetMinLevelAsync(Guid productId, SetMinLevelRequest r, Guid by, CancellationToken ct = default)
    {
        if (r.MinUnits < 0 || r.MinUnits > MaxUnits) return AdminResult<StockLevel>.Fail(AdminError.Invalid, $"The minimum must be between 0 and {MaxUnits}");
        if (!await store.SetMinLevelAsync(productId, r.MinUnits, by, ct)) return AdminResult<StockLevel>.Fail(AdminError.NotFound, "Product not found");
        return AdminResult<StockLevel>.Ok((await store.GetLevelAsync(productId, ct))!);
    }

    /// <summary>
    /// Pre-orders containing the product, oldest first. Each is released only when every line can be held in full: it is reserved first, then moved
    /// to requested, and if it cannot be (not enough stock, or the order changed meanwhile) what was held is given back.
    /// </summary>
    public async Task<int> ReleasePreordersAsync(Guid productId, CancellationToken ct = default)
    {
        var released = 0;
        foreach (var id in await store.ListPreordersWithProductAsync(productId, ct))
        {
            var order = await orders.GetOrderAsync(id, ct);
            if (order is null || order.Status != OrderStatus.Preorder) continue;
            var lines = order.Lines.Select(l => new ReservationLine(l.ProductId, l.QtyRequested)).ToList();
            var held = await store.ReserveAsync(id, lines, ct);
            var covered = lines.All(l => held.Any(h => h.ProductId == l.ProductId && h.Qty >= l.Qty));
            if (!covered || !await orders.TransitionAsync(id, OrderStatus.Preorder, OrderStatus.Requested, null, "Stock arrived", ct))
            {
                await store.ReleaseAsync(id, ct);
                continue;
            }
            released++;
            try { await events.PublishAsync(new OrderStatusChanged(order.Id, order.OrderNo, order.PharmacyId, OrderStatus.Preorder, OrderStatus.Requested, null, "Stock arrived"), ct); }
            catch { /* the pharmacy is told on a best-effort basis */ }
        }
        return released;
    }

    private async Task TryAuditAsync(Guid by, string action, Guid productId, string after, CancellationToken ct)
    {
        try { await audit.WriteAsync(new AuditRecord(by, action, "product", productId.ToString(), AfterJson: after), ct); }
        catch { /* the stock movement log is the record of what happened; a failed audit row never undoes it */ }
    }

    private static (string? Value, string? Error) Note(string? note)
    {
        var n = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        return n is { Length: > MaxNote } ? (null, $"The note is limited to {MaxNote} characters") : (n, null);
    }
}

/// <summary>What the shop and the order service ask about stock: free units per product.</summary>
public sealed class InventoryStockAvailability(IInventoryStore store) : IStockAvailability
{
    public Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default) => store.GetAvailableAsync(productIds, ct);
}

/// <summary>Holds stock for orders from the moment they are placed and gives it back when they are cancelled or rejected.</summary>
public sealed class InventoryStockReservation(IInventoryStore store) : IStockReservation
{
    public async Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) => _ = await store.ReserveAsync(orderId, lines, ct);
    public Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) => store.ResizeAsync(orderId, lines, ct);
    public Task ReleaseAsync(Guid orderId, CancellationToken ct = default) => store.ReleaseAsync(orderId, ct);
}
