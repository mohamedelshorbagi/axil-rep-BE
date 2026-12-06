using AxilRep.Application.Orders;

namespace AxilRep.Application.Inventory;

public static class MovementType
{
    public const string Receipt = "receipt", Issue = "issue", Adjustment = "adjustment", ReturnIn = "return_in", WriteOff = "write_off";
}

/// <summary>Stock of one product. Available = on hand minus what open orders hold; it can be below zero only after a stock count took stock that was already promised.</summary>
public sealed record StockLevel(Guid ProductId, string Code, string NameEn, string NameAr, long OnHand, long Reserved, long Available, int? MinUnits, bool Low);

public sealed record StockLevelPage(IReadOnlyList<StockLevel> Items, int Total);

public sealed record StockBatchView(Guid Id, Guid ProductId, string BatchNo, DateOnly ExpiryDate, int Units, bool Expired);

public sealed record StockMovementView(long Id, Guid BatchId, string BatchNo, Guid ProductId, string Type, int Units, string? RefType, Guid? RefId, Guid? UserId, string? Note, DateTimeOffset At);

public sealed record StockMovementPage(IReadOnlyList<StockMovementView> Items, int Total);

/// <summary>Stock arriving. A batch number already known for the product adds to that batch (its expiry must match); a new one creates it.</summary>
public sealed record ReceiveStockRequest(Guid ProductId, string? BatchNo, DateOnly? ExpiryDate, int Units, string? Note);

/// <summary>A stock count: the batch now holds <see cref="NewUnits"/>. The difference is logged as an adjustment, so a note is required.</summary>
public sealed record CountStockRequest(Guid BatchId, int NewUnits, string? Note);

/// <summary>Damaged or expired stock leaves the shelf. It cannot cut into what open orders already hold.</summary>
public sealed record WriteOffRequest(Guid BatchId, int Units, string? Note);

public sealed record SetMinLevelRequest(int MinUnits);

public enum ReceiveOutcome { Ok, ProductNotFound, ExpiryMismatch }

public enum MoveOutcome { Ok, NotFound, WouldGoNegative, NotEnoughFree }

public sealed record ReceiveResult(ReceiveOutcome Outcome, Guid? BatchId);

/// <summary>What leaving the warehouse for an order took out, and what the batches could not cover.</summary>
public sealed record IssueResult(IReadOnlyList<ReservationLine> Issued, IReadOnlyList<ReservationLine> Short);

/// <summary>
/// Everything the stock needs, done as one transaction each. Reservations never take more than what is free (two orders reserving the
/// same product take turns), and stock never goes below zero in any batch.
/// </summary>
public interface IInventoryStore
{
    Task<StockLevelPage> ListLevelsAsync(string? search, bool lowOnly, int skip, int take, CancellationToken ct = default);
    Task<StockLevel?> GetLevelAsync(Guid productId, CancellationToken ct = default);
    Task<IReadOnlyList<StockBatchView>> ListBatchesAsync(Guid productId, bool includeEmpty, CancellationToken ct = default);
    Task<StockBatchView?> GetBatchAsync(Guid batchId, CancellationToken ct = default);
    Task<StockMovementPage> ListMovementsAsync(Guid? productId, Guid? batchId, int skip, int take, CancellationToken ct = default);

    Task<ReceiveResult> ReceiveAsync(Guid productId, string batchNo, DateOnly expiry, int units, Guid? userId, string? note, CancellationToken ct = default);
    /// <summary>Takes <paramref name="units"/> (positive) out of a batch as a write-off, refusing when the batch holds less or when it would leave other orders short.</summary>
    Task<MoveOutcome> WriteOffAsync(Guid batchId, int units, Guid? userId, string? note, CancellationToken ct = default);
    /// <summary>Sets the batch to <paramref name="newUnits"/> and logs the difference (nothing is logged when it did not change).</summary>
    Task<MoveOutcome> CountAsync(Guid batchId, int newUnits, Guid? userId, string? note, CancellationToken ct = default);
    /// <summary>Puts returned, sellable units back into a batch (the returns workflow calls this).</summary>
    Task<MoveOutcome> ReturnInAsync(Guid batchId, int units, Guid? userId, string refType, Guid refId, string? note, CancellationToken ct = default);
    Task<bool> SetMinLevelAsync(Guid productId, int minUnits, Guid? userId, CancellationToken ct = default);

    /// <summary>Available now (on hand minus reserved, never below zero) for the products that have stock records.</summary>
    Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
    /// <summary>Holds as much of each line as is free and returns what was really held (a line may be held in part or not at all). Safe to repeat for the same order.</summary>
    Task<IReadOnlyList<ReservationLine>> ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default);
    /// <summary>Lowers what is held for the order to the given lines (a line left out is released). Never holds more than before.</summary>
    Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default);
    Task ReleaseAsync(Guid orderId, CancellationToken ct = default);
    /// <summary>Takes the held units of the order out of the batches, earliest expiry first, skipping expired batches, and closes the reservations it covered in full.</summary>
    Task<IssueResult> IssueAsync(Guid orderId, Guid? userId, CancellationToken ct = default);
    /// <summary>Pre-orders (oldest first) that contain the product.</summary>
    Task<IReadOnlyList<Guid>> ListPreordersWithProductAsync(Guid productId, CancellationToken ct = default);
}
