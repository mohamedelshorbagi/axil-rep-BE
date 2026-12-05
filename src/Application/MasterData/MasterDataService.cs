using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.MasterData;

public enum MasterList { Areas, Specialties, Classes, ExpenseTypes, ProductLines }

/// <summary>One row of any master list. Fields that do not apply to a list stay null (ParentId only for areas, Kind only for classes, SortOrder only for product lines).</summary>
public sealed record MasterItem(Guid Id, string Code, string NameEn, string NameAr, bool Active, Guid? ParentId, string? Kind, int? SortOrder);

public sealed record MasterInput(string Code, string NameEn, string NameAr, bool Active = true, Guid? ParentId = null, string? Kind = null, int? SortOrder = null);

public enum DeleteOutcome { Deleted, NotFound, InUse }

public interface IMasterDataStore
{
    Task<IReadOnlyList<MasterItem>> ListAsync(MasterList list, string? kind, bool includeInactive, CancellationToken ct = default);
    Task<MasterItem?> GetAsync(MasterList list, Guid id, CancellationToken ct = default);
    Task<bool> CodeTakenAsync(MasterList list, string code, string? kind, Guid? exceptId, CancellationToken ct = default);
    Task<Guid?> GetParentIdAsync(Guid areaId, CancellationToken ct = default);
    Task<Guid> CreateAsync(MasterList list, MasterInput input, AuditRecord audit, CancellationToken ct = default);
    Task UpdateAsync(MasterList list, Guid id, MasterInput input, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Removes the row and writes the audit record together. InUse when other data still points at it (then deactivate instead).</summary>
    Task<DeleteOutcome> DeleteAsync(MasterList list, Guid id, AuditRecord audit, CancellationToken ct = default);
}

public sealed class MasterDataService(IMasterDataStore store)
{
    private static readonly string[] ClassKinds = ["doctor", "pharmacy"];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static string EntityType(MasterList l) => l switch
    {
        MasterList.Areas => "area",
        MasterList.Specialties => "specialty",
        MasterList.Classes => "customer_class",
        MasterList.ExpenseTypes => "expense_type",
        _ => "product_line"
    };

    public Task<IReadOnlyList<MasterItem>> ListAsync(MasterList list, string? kind, bool includeInactive, CancellationToken ct = default) =>
        store.ListAsync(list, list == MasterList.Classes ? kind : null, includeInactive, ct);

    public async Task<AdminResult<MasterItem>> CreateAsync(MasterList list, MasterInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var clean = Clean(list, input);
        var invalid = await ValidateAsync(list, clean, null, ct);
        if (invalid is not null) return AdminResult<MasterItem>.Fail(invalid.Value.Error, invalid.Value.Message);

        var id = await store.CreateAsync(list, clean, new AuditRecord(actor, EntityType(list) + ".create", EntityType(list), null, AfterJson: Json(clean), Ip: ip), ct);
        return AdminResult<MasterItem>.Ok((await store.GetAsync(list, id, ct))!);
    }

    public async Task<AdminResult<MasterItem>> UpdateAsync(MasterList list, Guid id, MasterInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetAsync(list, id, ct);
        if (existing is null) return AdminResult<MasterItem>.Fail(AdminError.NotFound, "Item not found");
        // the kind of a class is fixed once created: doctors' and pharmacies' classes are separate lists
        if (list == MasterList.Classes && input.Kind is not null && input.Kind != existing.Kind)
            return AdminResult<MasterItem>.Fail(AdminError.Invalid, "The kind of a class cannot be changed");
        var clean = Clean(list, input with { Kind = existing.Kind });
        var invalid = await ValidateAsync(list, clean, existing, ct);
        if (invalid is not null) return AdminResult<MasterItem>.Fail(invalid.Value.Error, invalid.Value.Message);

        var audit = new AuditRecord(actor, EntityType(list) + ".update", EntityType(list), id.ToString(), Json(existing), Json(clean), ip);
        await store.UpdateAsync(list, id, clean, audit, ct);
        return AdminResult<MasterItem>.Ok((await store.GetAsync(list, id, ct))!);
    }

    public async Task<AdminResult<bool>> DeleteAsync(MasterList list, Guid id, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetAsync(list, id, ct);
        if (existing is null) return AdminResult<bool>.Fail(AdminError.NotFound, "Item not found");
        var outcome = await store.DeleteAsync(list, id, new AuditRecord(actor, EntityType(list) + ".delete", EntityType(list), id.ToString(), Json(existing), Ip: ip), ct);
        return outcome switch
        {
            DeleteOutcome.Deleted => AdminResult<bool>.Ok(true),
            DeleteOutcome.NotFound => AdminResult<bool>.Fail(AdminError.NotFound, "Item not found"),
            _ => AdminResult<bool>.Fail(AdminError.Conflict, "This item is in use. Deactivate it instead of deleting it")
        };
    }

    private static MasterInput Clean(MasterList list, MasterInput i) => i with
    {
        Code = i.Code?.Trim() ?? "",
        NameEn = i.NameEn?.Trim() ?? "",
        NameAr = i.NameAr?.Trim() ?? "",
        ParentId = list == MasterList.Areas ? i.ParentId : null,
        Kind = list == MasterList.Classes ? i.Kind : null,
        SortOrder = list == MasterList.ProductLines ? i.SortOrder ?? 0 : null
    };

    private async Task<(AdminError Error, string Message)?> ValidateAsync(MasterList list, MasterInput i, MasterItem? existing, CancellationToken ct)
    {
        if (i.Code.Length == 0) return (AdminError.Invalid, "Code is required");
        if (i.Code.Length > 40) return (AdminError.Invalid, "Code is too long (at most 40 characters)");
        if (i.NameEn.Length == 0 || i.NameAr.Length == 0) return (AdminError.Invalid, "The English and Arabic names are required");
        if (i.NameEn.Length > 200 || i.NameAr.Length > 200) return (AdminError.Invalid, "A name is too long (at most 200 characters)");
        if (list == MasterList.Classes && (i.Kind is null || !ClassKinds.Contains(i.Kind))) return (AdminError.Invalid, "Kind must be doctor or pharmacy");
        if (list == MasterList.ProductLines && i.SortOrder is < 0 or > 10_000) return (AdminError.Invalid, "Sort order must be between 0 and 10000");
        if (await store.CodeTakenAsync(list, i.Code, i.Kind, existing?.Id, ct)) return (AdminError.Conflict, "This code is already used");

        if (list == MasterList.Areas && i.ParentId is { } parent)
        {
            if (parent == existing?.Id) return (AdminError.Invalid, "An area cannot be its own parent");
            if (await store.GetAsync(list, parent, ct) is null) return (AdminError.Invalid, "Parent area not found");
            var seen = new HashSet<Guid>();
            for (Guid? cursor = parent; cursor is { } c && seen.Add(c); cursor = await store.GetParentIdAsync(c, ct))
                if (c == existing?.Id) return (AdminError.Invalid, "This parent would create a loop");
        }
        return null;
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, Web);
}
