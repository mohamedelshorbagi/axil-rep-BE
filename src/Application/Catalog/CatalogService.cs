using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Catalog;

/// <summary>auto: availability follows stock. available / unavailable: set by hand by the warehouse or admin.</summary>
public static class AvailabilityOverride
{
    public const string Auto = "auto", Available = "available", Unavailable = "unavailable";
    public static readonly string[] All = [Auto, Available, Unavailable];
}

/// <summary>The editable fields of a product. Prices are EGP; the server recalculates every order price from these.</summary>
public sealed record ProductInput(
    string Code, Guid LineId, string NameEn, string NameAr, decimal PharmacyPrice, decimal PublicPrice,
    string? Dose = null, string? Pack = null, decimal ProductDiscountPct = 0,
    string? DescriptionEn = null, string? DescriptionAr = null, string? UseEn = null, string? UseAr = null,
    string? HowToEn = null, string? HowToAr = null, string? StorageEn = null, string? StorageAr = null, bool Active = true);

/// <summary>A product as every app sees it. PreOrder is derived (see <see cref="CatalogService.IsPreOrder"/>); AvailableStock is null while no stock data exists.</summary>
public sealed record Product(
    Guid Id, string Code, Guid LineId, string NameEn, string NameAr, string? Dose, string? Pack,
    decimal PharmacyPrice, decimal PublicPrice, decimal ProductDiscountPct,
    string? DescriptionEn, string? DescriptionAr, string? UseEn, string? UseAr,
    string? HowToEn, string? HowToAr, string? StorageEn, string? StorageAr,
    string AvailabilityOverride, bool Active, bool PreOrder = false, int? AvailableStock = null);

public sealed record ProductQuery(Guid? LineId = null, string? Search = null, bool IncludeInactive = false, int Skip = 0, int Take = 50);

public sealed record ProductPage(IReadOnlyList<Product> Items, int Total);

public interface IProductStore
{
    Task<ProductPage> ListAsync(ProductQuery query, CancellationToken ct = default);
    Task<Product?> GetAsync(Guid id, CancellationToken ct = default);
    Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default);
    Task<bool> LineExistsAsync(Guid lineId, CancellationToken ct = default);
    /// <summary>Each write saves the product change and its audit record in one transaction.</summary>
    Task<Guid> CreateAsync(ProductInput input, AuditRecord audit, CancellationToken ct = default);
    Task UpdateAsync(Guid id, ProductInput input, AuditRecord audit, CancellationToken ct = default);
    Task SetOverrideAsync(Guid id, string value, AuditRecord audit, CancellationToken ct = default);
}

/// <summary>
/// Available stock per product (on hand minus reserved). The inventory service (E5) implements this later;
/// until then <see cref="NoStockAvailability"/> reports nothing, which means "stock unknown, treat as in stock".
/// </summary>
public interface IStockAvailability
{
    Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
}

public sealed class NoStockAvailability : IStockAvailability
{
    public Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());
}

public sealed class CatalogService(IProductStore store, IStockAvailability stock)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const decimal MaxPrice = 9_999_999_999.99m;

    /// <summary>Pre-order when the warehouse marked it unavailable, or (override auto) when known available stock is 0 or less. "available" forces in stock.</summary>
    public static bool IsPreOrder(string availabilityOverride, int? availableStock) => availabilityOverride switch
    {
        AvailabilityOverride.Unavailable => true,
        AvailabilityOverride.Available => false,
        _ => availableStock is <= 0
    };

    public async Task<ProductPage> ListAsync(ProductQuery q, CancellationToken ct = default)
    {
        var page = await store.ListAsync(q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 200), Search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim() }, ct);
        var levels = await stock.GetAvailableAsync(page.Items.Select(p => p.Id).ToList(), ct);
        return page with { Items = page.Items.Select(p => WithAvailability(p, levels)).ToList() };
    }

    public async Task<Product?> GetAsync(Guid id, bool includeInactive, CancellationToken ct = default)
    {
        var p = await store.GetAsync(id, ct);
        if (p is null || (!p.Active && !includeInactive)) return null;
        return WithAvailability(p, await stock.GetAvailableAsync([id], ct));
    }

    public async Task<AdminResult<Product>> CreateAsync(ProductInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var clean = Clean(input);
        var invalid = await ValidateAsync(clean, null, ct);
        if (invalid is not null) return AdminResult<Product>.Fail(invalid.Value.Error, invalid.Value.Message);
        var id = await store.CreateAsync(clean, new AuditRecord(actor, "product.create", "product", null, AfterJson: Json(clean), Ip: ip), ct);
        return AdminResult<Product>.Ok((await GetAsync(id, true, ct))!);
    }

    public async Task<AdminResult<Product>> UpdateAsync(Guid id, ProductInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetAsync(id, ct);
        if (existing is null) return AdminResult<Product>.Fail(AdminError.NotFound, "Product not found");
        var clean = Clean(input);
        var invalid = await ValidateAsync(clean, id, ct);
        if (invalid is not null) return AdminResult<Product>.Fail(invalid.Value.Error, invalid.Value.Message);
        await store.UpdateAsync(id, clean, new AuditRecord(actor, "product.update", "product", id.ToString(), Json(ToInput(existing)), Json(clean), ip), ct);
        return AdminResult<Product>.Ok((await GetAsync(id, true, ct))!);
    }

    public async Task<AdminResult<Product>> SetOverrideAsync(Guid id, string? value, Guid actor, string? ip, CancellationToken ct = default)
    {
        if (value is null || !AvailabilityOverride.All.Contains(value))
            return AdminResult<Product>.Fail(AdminError.Invalid, "Availability must be auto, available or unavailable");
        var existing = await store.GetAsync(id, ct);
        if (existing is null) return AdminResult<Product>.Fail(AdminError.NotFound, "Product not found");
        if (existing.AvailabilityOverride != value)
            await store.SetOverrideAsync(id, value, new AuditRecord(actor, "product.availability", "product", id.ToString(),
                Json(new { availabilityOverride = existing.AvailabilityOverride }), Json(new { availabilityOverride = value }), ip), ct);
        return AdminResult<Product>.Ok((await GetAsync(id, true, ct))!);
    }

    private static Product WithAvailability(Product p, IReadOnlyDictionary<Guid, int> levels)
    {
        int? level = levels.TryGetValue(p.Id, out var n) ? n : null;
        return p with { AvailableStock = level, PreOrder = IsPreOrder(p.AvailabilityOverride, level) };
    }

    private static ProductInput ToInput(Product p) => new(p.Code, p.LineId, p.NameEn, p.NameAr, p.PharmacyPrice, p.PublicPrice, p.Dose, p.Pack,
        p.ProductDiscountPct, p.DescriptionEn, p.DescriptionAr, p.UseEn, p.UseAr, p.HowToEn, p.HowToAr, p.StorageEn, p.StorageAr, p.Active);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static ProductInput Clean(ProductInput i) => i with
    {
        Code = (i.Code ?? "").Trim(), NameEn = (i.NameEn ?? "").Trim(), NameAr = (i.NameAr ?? "").Trim(),
        Dose = Blank(i.Dose), Pack = Blank(i.Pack),
        DescriptionEn = Blank(i.DescriptionEn), DescriptionAr = Blank(i.DescriptionAr), UseEn = Blank(i.UseEn), UseAr = Blank(i.UseAr),
        HowToEn = Blank(i.HowToEn), HowToAr = Blank(i.HowToAr), StorageEn = Blank(i.StorageEn), StorageAr = Blank(i.StorageAr)
    };

    private async Task<(AdminError Error, string Message)?> ValidateAsync(ProductInput i, Guid? exceptId, CancellationToken ct)
    {
        if (i.Code.Length == 0 || i.Code.Length > 40) return (AdminError.Invalid, "Code is required (40 characters at most)");
        if (i.NameEn.Length == 0 || i.NameEn.Length > 200 || i.NameAr.Length == 0 || i.NameAr.Length > 200)
            return (AdminError.Invalid, "English and Arabic names are required (200 characters at most)");
        if ((i.Dose?.Length ?? 0) > 100 || (i.Pack?.Length ?? 0) > 100) return (AdminError.Invalid, "Dose and pack are limited to 100 characters");
        if (new[] { i.DescriptionEn, i.DescriptionAr, i.UseEn, i.UseAr, i.HowToEn, i.HowToAr, i.StorageEn, i.StorageAr }.Any(t => (t?.Length ?? 0) > 4000))
            return (AdminError.Invalid, "Descriptive texts are limited to 4000 characters");
        if (!ValidMoney(i.PharmacyPrice) || !ValidMoney(i.PublicPrice)) return (AdminError.Invalid, "Prices must be between 0 and 9,999,999,999.99 with at most 2 decimals");
        if (i.ProductDiscountPct < 0 || i.ProductDiscountPct > 100 || decimal.Round(i.ProductDiscountPct, 2) != i.ProductDiscountPct)
            return (AdminError.Invalid, "Product discount must be between 0 and 100 with at most 2 decimals");
        if (!await store.LineExistsAsync(i.LineId, ct)) return (AdminError.Invalid, "Product line does not exist");
        if (await store.CodeTakenAsync(i.Code, exceptId, ct)) return (AdminError.Conflict, "This code is already used by another product");
        return null;
    }

    private static bool ValidMoney(decimal v) => v >= 0 && v <= MaxPrice && decimal.Round(v, 2) == v;

    private static string Json(object value) => JsonSerializer.Serialize(value, Web);
}
