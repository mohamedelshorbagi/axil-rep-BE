using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.PharmacyStock;

public sealed record StockCaller(Guid UserId, bool CanRecord, bool CanView, IReadOnlyList<string> Scopes);
public sealed record StockItemInput(Guid ProductId, int Quantity, Guid? ClientRecordId);
public sealed record RecordStockRequest(Guid PharmacyId, Guid? VisitId, IReadOnlyList<StockItemInput>? Items);
public sealed record RecordStockResult(int Saved, int Duplicates);
public sealed record StockLine(Guid ProductId, string Code, string NameEn, string NameAr, int Quantity, DateTimeOffset RecordedAt, Guid? VisitId);
public sealed record StockHistoryRow(Guid Id, int Quantity, Guid? VisitId, Guid? RecordedBy, DateTimeOffset RecordedAt);
public sealed record AvailabilityInput(Guid ProductId, bool Available, int? Quantity);
public sealed record SetAvailabilityRequest(IReadOnlyList<AvailabilityInput>? Items);
public sealed record AvailabilityRow(Guid ProductId, string Code, string NameEn, string NameAr, bool Available, int? Quantity);
public sealed record VisitPhotoRequest(Guid FileId, string? Caption, DateTimeOffset? TakenAt, Guid? ClientPhotoId);
public sealed record VisitPhotoView(Guid Id, Guid VisitId, Guid FileId, string? Caption, DateTimeOffset? TakenAt, DateTimeOffset CreatedAt);
public sealed record VisitRef(Guid Id, Guid RepId, Guid? PharmacyId, string Status);
public sealed record PharmacyPlace(Guid Id, Guid? AreaId, bool Active);

public interface IPharmacyStockStore
{
    Task<PharmacyPlace?> PharmacyAsync(Guid id, CancellationToken ct = default);
    /// <summary>The pharmacy is in one of the rep's areas or linked to one of the rep's doctors.</summary>
    Task<bool> RepMayWorkWithAsync(Guid repId, Guid pharmacyId, CancellationToken ct = default);
    Task<int> CountProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<VisitRef?> VisitAsync(Guid id, CancellationToken ct = default);
    Task<RecordStockResult> RecordAsync(Guid pharmacyId, Guid? visitId, IReadOnlyList<StockItemInput> items, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<StockLine>> LatestAsync(Guid pharmacyId, CancellationToken ct = default);
    Task<IReadOnlyList<StockHistoryRow>> HistoryAsync(Guid pharmacyId, Guid productId, int take, CancellationToken ct = default);
    /// <summary>Saves each product's answer for the visit (a second answer replaces the first). False when the visit was completed in the meantime.</summary>
    Task<bool> SetAvailabilityAsync(Guid visitId, IReadOnlyList<AvailabilityInput> items, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<AvailabilityRow>> AvailabilityAsync(Guid visitId, CancellationToken ct = default);
    Task<bool> PhotoFileUsableAsync(Guid fileId, CancellationToken ct = default);
    /// <summary>The stored photo, or the earlier one when the phone sent the same client id again; null when the file belongs to another photo.</summary>
    Task<VisitPhotoView?> AddPhotoAsync(Guid visitId, VisitPhotoRequest r, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<VisitPhotoView>> PhotosAsync(Guid visitId, CancellationToken ct = default);
}

/// <summary>
/// What a rep finds on a pharmacy's shelves. Stock counts are a history (a new count is a new row, never an edit) and the latest one per product is what is read back; the phone's record id makes a retry harmless.
/// During a pharmacy visit the rep also ticks which products are available (with an optional quantity) and attaches photos; availability is locked once the visit is completed.
/// A rep works with pharmacies of their areas or linked to their doctors; a manager with the view right reads pharmacies of their areas.
/// </summary>
public sealed class PharmacyStockService(IPharmacyStockStore store)
{
    public const int MaxItems = 200, MaxQuantity = 1_000_000, MaxCaption = 200;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private async Task<AdminResult<PharmacyPlace>> ReadableAsync(Guid pharmacyId, StockCaller who, CancellationToken ct)
    {
        var p = await store.PharmacyAsync(pharmacyId, ct);
        if (p is null) return Fail<PharmacyPlace>(AdminError.NotFound, "Pharmacy not found.");
        var ok = (who.CanView && OrderDeskService.InScope(p.AreaId, who.Scopes)) || (who.CanRecord && await store.RepMayWorkWithAsync(who.UserId, pharmacyId, ct));
        return ok ? AdminResult<PharmacyPlace>.Ok(p) : Fail<PharmacyPlace>(AdminError.NotFound, "Pharmacy not found.");
    }

    public async Task<AdminResult<RecordStockResult>> RecordAsync(RecordStockRequest r, StockCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanRecord) return Fail<RecordStockResult>(AdminError.Forbidden, "Only a rep records stock.");
        var items = r.Items ?? [];
        if (items.Count == 0 || items.Count > MaxItems) return Fail<RecordStockResult>(AdminError.Invalid, $"Send from 1 to {MaxItems} products.");
        if (items.Any(i => i.Quantity < 0 || i.Quantity > MaxQuantity)) return Fail<RecordStockResult>(AdminError.Invalid, $"A quantity is from 0 to {MaxQuantity}.");
        if (items.Select(i => i.ProductId).Distinct().Count() != items.Count) return Fail<RecordStockResult>(AdminError.Invalid, "A product appears twice.");
        var p = await store.PharmacyAsync(r.PharmacyId, ct);
        if (p is null || !await store.RepMayWorkWithAsync(who.UserId, r.PharmacyId, ct)) return Fail<RecordStockResult>(AdminError.NotFound, "Pharmacy not found.");
        if (!p.Active) return Fail<RecordStockResult>(AdminError.Invalid, "This pharmacy is not active.");
        if (r.VisitId is { } vid)
        {
            var v = await store.VisitAsync(vid, ct);
            if (v is null || v.RepId != who.UserId) return Fail<RecordStockResult>(AdminError.NotFound, "Visit not found.");
            if (v.PharmacyId != r.PharmacyId) return Fail<RecordStockResult>(AdminError.Invalid, "That visit was not to this pharmacy.");
        }
        if (await store.CountProductsAsync(items.Select(i => i.ProductId).ToList(), ct) != items.Count) return Fail<RecordStockResult>(AdminError.Invalid, "Unknown product.");
        var audit = new AuditRecord(who.UserId, "pharmacy_stock.record", "pharmacy", r.PharmacyId.ToString(), AfterJson: Json(new { visitId = r.VisitId, products = items.Count }), Ip: ip);
        return AdminResult<RecordStockResult>.Ok(await store.RecordAsync(r.PharmacyId, r.VisitId, items, who.UserId, audit, ct));
    }

    public async Task<AdminResult<IReadOnlyList<StockLine>>> LatestAsync(Guid pharmacyId, StockCaller who, CancellationToken ct = default)
    {
        var p = await ReadableAsync(pharmacyId, who, ct);
        return p.Succeeded ? AdminResult<IReadOnlyList<StockLine>>.Ok(await store.LatestAsync(pharmacyId, ct)) : Fail<IReadOnlyList<StockLine>>(p.Error!.Value, p.Message!);
    }

    public async Task<AdminResult<IReadOnlyList<StockHistoryRow>>> HistoryAsync(Guid pharmacyId, Guid productId, int take, StockCaller who, CancellationToken ct = default)
    {
        var p = await ReadableAsync(pharmacyId, who, ct);
        return p.Succeeded ? AdminResult<IReadOnlyList<StockHistoryRow>>.Ok(await store.HistoryAsync(pharmacyId, productId, Math.Clamp(take, 1, 200), ct)) : Fail<IReadOnlyList<StockHistoryRow>>(p.Error!.Value, p.Message!);
    }

    private async Task<AdminResult<VisitRef>> OwnPharmacyVisitAsync(Guid visitId, StockCaller who, bool forWrite, CancellationToken ct)
    {
        var v = await store.VisitAsync(visitId, ct);
        if (v is null) return Fail<VisitRef>(AdminError.NotFound, "Visit not found.");
        if (v.RepId != who.UserId)
        {
            // a manager with the view right may read the visit of a pharmacy in their areas
            if (forWrite || !who.CanView || v.PharmacyId is not { } ph || !(await ReadableAsync(ph, who, ct)).Succeeded) return Fail<VisitRef>(AdminError.NotFound, "Visit not found.");
        }
        if (v.PharmacyId is null) return Fail<VisitRef>(AdminError.Invalid, "Availability and shelf photos belong to pharmacy visits.");
        return AdminResult<VisitRef>.Ok(v);
    }

    public async Task<AdminResult<IReadOnlyList<AvailabilityRow>>> SetAvailabilityAsync(Guid visitId, SetAvailabilityRequest r, StockCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanRecord) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Forbidden, "Only a rep records availability.");
        var items = r.Items ?? [];
        if (items.Count == 0 || items.Count > MaxItems) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Invalid, $"Send from 1 to {MaxItems} products.");
        if (items.Select(i => i.ProductId).Distinct().Count() != items.Count) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Invalid, "A product appears twice.");
        if (items.Any(i => i.Quantity is < 0 or > MaxQuantity)) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Invalid, $"A quantity is from 0 to {MaxQuantity}.");
        if (items.Any(i => !i.Available && (i.Quantity ?? 0) != 0)) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Invalid, "A product that is not available has no quantity.");
        var v = await OwnPharmacyVisitAsync(visitId, who, true, ct);
        if (!v.Succeeded) return Fail<IReadOnlyList<AvailabilityRow>>(v.Error!.Value, v.Message!);
        if (v.Value!.Status == "completed") return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Conflict, "The visit is completed; availability is locked.");
        if (await store.CountProductsAsync(items.Select(i => i.ProductId).ToList(), ct) != items.Count) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Invalid, "Unknown product.");
        var clean = items.Select(i => i with { Quantity = i.Available ? i.Quantity : null }).ToList();
        var audit = new AuditRecord(who.UserId, "visit.availability", "visit", visitId.ToString(), AfterJson: Json(new { products = clean.Count }), Ip: ip);
        if (!await store.SetAvailabilityAsync(visitId, clean, audit, ct)) return Fail<IReadOnlyList<AvailabilityRow>>(AdminError.Conflict, "The visit is completed; availability is locked.");
        return AdminResult<IReadOnlyList<AvailabilityRow>>.Ok(await store.AvailabilityAsync(visitId, ct));
    }

    public async Task<AdminResult<IReadOnlyList<AvailabilityRow>>> AvailabilityAsync(Guid visitId, StockCaller who, CancellationToken ct = default)
    {
        var v = await OwnPharmacyVisitAsync(visitId, who, false, ct);
        return v.Succeeded ? AdminResult<IReadOnlyList<AvailabilityRow>>.Ok(await store.AvailabilityAsync(visitId, ct)) : Fail<IReadOnlyList<AvailabilityRow>>(v.Error!.Value, v.Message!);
    }

    /// <summary>Photos may arrive after the visit is completed (the phone syncs late); the stored file comes from file storage.</summary>
    public async Task<AdminResult<VisitPhotoView>> AddPhotoAsync(Guid visitId, VisitPhotoRequest r, StockCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanRecord) return Fail<VisitPhotoView>(AdminError.Forbidden, "Only a rep adds photos.");
        var caption = string.IsNullOrWhiteSpace(r.Caption) ? null : r.Caption.Trim();
        if ((caption?.Length ?? 0) > MaxCaption) return Fail<VisitPhotoView>(AdminError.Invalid, $"The caption is limited to {MaxCaption} characters.");
        var v = await OwnPharmacyVisitAsync(visitId, who, true, ct);
        if (!v.Succeeded) return Fail<VisitPhotoView>(v.Error!.Value, v.Message!);
        if (!await store.PhotoFileUsableAsync(r.FileId, ct) && r.ClientPhotoId is null) return Fail<VisitPhotoView>(AdminError.Invalid, "The photo file was not found or is already used.");
        var saved = await store.AddPhotoAsync(visitId, r with { Caption = caption }, new AuditRecord(who.UserId, "visit.photo", "visit", visitId.ToString(), Ip: ip), ct);
        return saved is null ? Fail<VisitPhotoView>(AdminError.Invalid, "The photo file was not found or is already used.") : AdminResult<VisitPhotoView>.Ok(saved);
    }

    public async Task<AdminResult<IReadOnlyList<VisitPhotoView>>> PhotosAsync(Guid visitId, StockCaller who, CancellationToken ct = default)
    {
        var v = await OwnPharmacyVisitAsync(visitId, who, false, ct);
        return v.Succeeded ? AdminResult<IReadOnlyList<VisitPhotoView>>.Ok(await store.PhotosAsync(visitId, ct)) : Fail<IReadOnlyList<VisitPhotoView>>(v.Error!.Value, v.Message!);
    }
}
