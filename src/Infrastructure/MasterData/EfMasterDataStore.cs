using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.MasterData;

/// <summary>One store for all five master lists. Each change is saved together with its audit row in one SaveChanges.</summary>
public sealed class EfMasterDataStore(AxilDbContext db) : IMasterDataStore
{
    public async Task<IReadOnlyList<MasterItem>> ListAsync(MasterList list, string? kind, bool includeInactive, CancellationToken ct = default)
    {
        switch (list)
        {
            case MasterList.Areas:
                return (await Filter(db.Areas, includeInactive).ToListAsync(ct)).Select(ToItem).ToList();
            case MasterList.Specialties:
                return (await Filter(db.Specialties, includeInactive).ToListAsync(ct)).Select(ToItem).ToList();
            case MasterList.Classes:
                var q = Filter(db.CustomerClasses, includeInactive);
                if (kind is not null) q = q.Where(c => c.Kind == kind);
                return (await q.ToListAsync(ct)).Select(ToItem).ToList();
            case MasterList.ExpenseTypes:
                return (await Filter(db.ExpenseTypes, includeInactive).ToListAsync(ct)).Select(ToItem).ToList();
            default:
                return (await db.ProductLines.AsNoTracking().Where(l => includeInactive || l.Active).OrderBy(l => l.SortOrder).ThenBy(l => l.Code).ToListAsync(ct)).Select(ToItem).ToList();
        }
    }

    private static IQueryable<T> Filter<T>(DbSet<T> set, bool includeInactive) where T : class, IMasterRow =>
        set.AsNoTracking().Where(x => includeInactive || x.Active).OrderBy(x => x.Code);

    public async Task<MasterItem?> GetAsync(MasterList list, Guid id, CancellationToken ct = default) => list switch
    {
        MasterList.Areas => await db.Areas.AsNoTracking().Where(x => x.Id == id).Select(x => ToItem(x)).FirstOrDefaultAsync(ct),
        MasterList.Specialties => await db.Specialties.AsNoTracking().Where(x => x.Id == id).Select(x => ToItem(x)).FirstOrDefaultAsync(ct),
        MasterList.Classes => await db.CustomerClasses.AsNoTracking().Where(x => x.Id == id).Select(x => ToItem(x)).FirstOrDefaultAsync(ct),
        MasterList.ExpenseTypes => await db.ExpenseTypes.AsNoTracking().Where(x => x.Id == id).Select(x => ToItem(x)).FirstOrDefaultAsync(ct),
        _ => await db.ProductLines.AsNoTracking().Where(x => x.Id == id).Select(x => ToItem(x)).FirstOrDefaultAsync(ct)
    };

    public Task<bool> CodeTakenAsync(MasterList list, string code, string? kind, Guid? exceptId, CancellationToken ct = default) => list switch
    {
        MasterList.Areas => db.Areas.AnyAsync(x => x.Code == code && x.Id != exceptId, ct),
        MasterList.Specialties => db.Specialties.AnyAsync(x => x.Code == code && x.Id != exceptId, ct),
        MasterList.Classes => db.CustomerClasses.AnyAsync(x => x.Code == code && x.Kind == kind && x.Id != exceptId, ct),
        MasterList.ExpenseTypes => db.ExpenseTypes.AnyAsync(x => x.Code == code && x.Id != exceptId, ct),
        _ => db.ProductLines.AnyAsync(x => x.Code == code && x.Id != exceptId, ct)
    };

    public async Task<Guid?> GetParentIdAsync(Guid areaId, CancellationToken ct = default) =>
        await db.Areas.AsNoTracking().Where(a => a.Id == areaId).Select(a => a.ParentId).FirstOrDefaultAsync(ct);

    public async Task<Guid> CreateAsync(MasterList list, MasterInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        switch (list)
        {
            case MasterList.Areas: db.Areas.Add(Fill(new AreaRow { Id = id, ParentId = i.ParentId }, i)); break;
            case MasterList.Specialties: db.Specialties.Add(Fill(new SpecialtyRow { Id = id }, i)); break;
            case MasterList.Classes: db.CustomerClasses.Add(Fill(new CustomerClassRow { Id = id, Kind = i.Kind! }, i)); break;
            case MasterList.ExpenseTypes: db.ExpenseTypes.Add(Fill(new ExpenseTypeRow { Id = id }, i)); break;
            default: db.ProductLines.Add(Fill(new ProductLineRow { Id = id, SortOrder = i.SortOrder ?? 0 }, i)); break;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        return id;
    }

    public async Task UpdateAsync(MasterList list, Guid id, MasterInput i, AuditRecord audit, CancellationToken ct = default)
    {
        switch (list)
        {
            case MasterList.Areas: { var r = await db.Areas.FirstAsync(x => x.Id == id, ct); Fill(r, i); r.ParentId = i.ParentId; break; }
            case MasterList.Specialties: Fill(await db.Specialties.FirstAsync(x => x.Id == id, ct), i); break;
            case MasterList.Classes: Fill(await db.CustomerClasses.FirstAsync(x => x.Id == id, ct), i); break;
            case MasterList.ExpenseTypes: Fill(await db.ExpenseTypes.FirstAsync(x => x.Id == id, ct), i); break;
            default: { var r = await db.ProductLines.FirstAsync(x => x.Id == id, ct); Fill(r, i); r.SortOrder = i.SortOrder ?? 0; break; }
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task<DeleteOutcome> DeleteAsync(MasterList list, Guid id, AuditRecord audit, CancellationToken ct = default)
    {
        object? row = list switch
        {
            MasterList.Areas => await db.Areas.FirstOrDefaultAsync(x => x.Id == id, ct),
            MasterList.Specialties => await db.Specialties.FirstOrDefaultAsync(x => x.Id == id, ct),
            MasterList.Classes => await db.CustomerClasses.FirstOrDefaultAsync(x => x.Id == id, ct),
            MasterList.ExpenseTypes => await db.ExpenseTypes.FirstOrDefaultAsync(x => x.Id == id, ct),
            _ => await db.ProductLines.FirstOrDefaultAsync(x => x.Id == id, ct)
        };
        if (row is null) return DeleteOutcome.NotFound;
        db.Remove(row);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        try
        {
            await db.SaveChangesAsync(ct);
            return DeleteOutcome.Deleted;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation })
        {
            // the foreign key stopped the delete; nothing was saved, so no audit row either
            db.ChangeTracker.Clear();
            return DeleteOutcome.InUse;
        }
    }

    private static T Fill<T>(T row, MasterInput i) where T : IMasterRow
    {
        row.Code = i.Code; row.NameEn = i.NameEn; row.NameAr = i.NameAr; row.Active = i.Active;
        return row;
    }

    private static MasterItem ToItem(AreaRow r) => new(r.Id, r.Code, r.NameEn, r.NameAr, r.Active, r.ParentId, null, null);
    private static MasterItem ToItem(SpecialtyRow r) => new(r.Id, r.Code, r.NameEn, r.NameAr, r.Active, null, null, null);
    private static MasterItem ToItem(CustomerClassRow r) => new(r.Id, r.Code, r.NameEn, r.NameAr, r.Active, null, r.Kind, null);
    private static MasterItem ToItem(ExpenseTypeRow r) => new(r.Id, r.Code, r.NameEn, r.NameAr, r.Active, null, null, null);
    private static MasterItem ToItem(ProductLineRow r) => new(r.Id, r.Code, r.NameEn, r.NameAr, r.Active, null, null, r.SortOrder);
}
