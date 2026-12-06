using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Catalog;

public sealed class EfProductStore(AxilDbContext db) : IProductStore
{
    public async Task<ProductPage> ListAsync(ProductQuery q, CancellationToken ct = default)
    {
        var rows = db.Products.AsNoTracking().Where(p => q.IncludeInactive || p.Active);
        if (q.LineId is { } line) rows = rows.Where(p => p.LineId == line);
        if (q.Search is { } s)
        {
            var like = "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            rows = rows.Where(p => EF.Functions.ILike(p.Code, like, "\\") || EF.Functions.ILike(p.NameEn, like, "\\") || p.NameAr.Contains(s));
        }
        var total = await rows.CountAsync(ct);
        var page = await rows.OrderBy(p => p.Code).Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        return new ProductPage(page.Select(ToProduct).ToList(), total);
    }

    public async Task<Product?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
        return row is null ? null : ToProduct(row);
    }

    public Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default) =>
        db.Products.AnyAsync(p => p.Code == code && p.Id != exceptId, ct);

    public Task<bool> LineExistsAsync(Guid lineId, CancellationToken ct = default) => db.ProductLines.AnyAsync(l => l.Id == lineId, ct);

    public async Task<Guid> CreateAsync(ProductInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var row = Fill(new ProductRow { Id = Guid.NewGuid() }, i);
        db.Products.Add(row);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = row.Id.ToString() }));
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task UpdateAsync(Guid id, ProductInput i, AuditRecord audit, CancellationToken ct = default)
    {
        Fill(await db.Products.FirstAsync(p => p.Id == id, ct), i);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task SetOverrideAsync(Guid id, string value, AuditRecord audit, CancellationToken ct = default)
    {
        (await db.Products.FirstAsync(p => p.Id == id, ct)).AvailabilityOverride = value;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    private static ProductRow Fill(ProductRow r, ProductInput i)
    {
        r.Code = i.Code; r.LineId = i.LineId; r.NameEn = i.NameEn; r.NameAr = i.NameAr; r.Dose = i.Dose; r.Pack = i.Pack;
        r.PharmacyPrice = i.PharmacyPrice; r.PublicPrice = i.PublicPrice; r.ProductDiscountPct = i.ProductDiscountPct;
        r.DescriptionEn = i.DescriptionEn; r.DescriptionAr = i.DescriptionAr; r.UseEn = i.UseEn; r.UseAr = i.UseAr;
        r.HowToEn = i.HowToEn; r.HowToAr = i.HowToAr; r.StorageEn = i.StorageEn; r.StorageAr = i.StorageAr; r.Active = i.Active;
        return r;
    }

    internal static Product ToProduct(ProductRow r) => new(r.Id, r.Code, r.LineId, r.NameEn, r.NameAr, r.Dose, r.Pack, r.PharmacyPrice, r.PublicPrice,
        r.ProductDiscountPct, r.DescriptionEn, r.DescriptionAr, r.UseEn, r.UseAr, r.HowToEn, r.HowToAr, r.StorageEn, r.StorageAr, r.AvailabilityOverride, r.Active);
}
