using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Notifications;

public sealed class EfPharmacySmsSwitchStore(AxilDbContext db) : IPharmacySmsSwitchStore
{
    private sealed class Row
    {
        public bool SpecialDiscount { get; set; }
        public bool Offers { get; set; }
        public bool Points { get; set; }
    }

    public async Task<PharmacySmsSwitches?> GetAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        var r = await db.Database.SqlQuery<Row>($"""
            SELECT sms_special_discount AS "SpecialDiscount", sms_offers AS "Offers", sms_points AS "Points" FROM pharmacy WHERE id = {pharmacyId}
            """).SingleOrDefaultAsync(ct);
        return r is null ? null : new PharmacySmsSwitches(r.SpecialDiscount, r.Offers, r.Points);
    }

    public async Task<bool> SetAsync(Guid pharmacyId, PharmacySmsSwitches s, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE pharmacy SET sms_special_discount = {s.SpecialDiscount}, sms_offers = {s.Offers}, sms_points = {s.Points} WHERE id = {pharmacyId}
            """, ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
