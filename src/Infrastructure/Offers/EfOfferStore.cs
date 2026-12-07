using AxilRep.Application.Admin;
using AxilRep.Application.Offers;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Offers;

public sealed class EfOfferStore(AxilDbContext db) : IOfferStore
{
    private const string Select = """
        SELECT id AS "Id", title_en AS "TitleEn", title_ar AS "TitleAr", body_en AS "BodyEn", body_ar AS "BodyAr", starts_at AS "StartsAt", ends_at AS "EndsAt", channel AS "Channel", area_id AS "AreaId",
               sms_estimated_count AS "SmsEstimatedCount", sms_estimated_cost AS "SmsEstimatedCost", status AS "Status", sent_at AS "SentAt", created_at AS "CreatedAt" FROM offer
        """;

    public async Task<Guid> CreateAsync(OfferInput i, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO offer (id, title_en, title_ar, body_en, body_ar, starts_at, ends_at, channel, area_id, created_by)
            VALUES ({id}, {i.TitleEn}, {i.TitleAr}, {i.BodyEn}, {i.BodyAr}, {i.StartsAt}, {i.EndsAt}, {i.Channel}, {i.AreaId}, {by})
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<OfferView?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<OfferView>(Select + " WHERE id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> UpdateDraftAsync(Guid id, OfferInput i, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE offer SET title_en = {i.TitleEn}, title_ar = {i.TitleAr}, body_en = {i.BodyEn}, body_ar = {i.BodyAr}, starts_at = {i.StartsAt}, ends_at = {i.EndsAt}, channel = {i.Channel}, area_id = {i.AreaId}
            WHERE id = {id} AND status = 'draft'
            """, ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DeleteDraftAsync(Guid id, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"DELETE FROM offer WHERE id = {id} AND status = 'draft'", ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<OfferView>> ListAsync(OfferFilter f, CancellationToken ct = default)
    {
        var hasStatus = f.Status is not null; var status = f.Status ?? "";
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        return await db.Database.SqlQueryRaw<OfferView>(Select + " WHERE ({0} = false OR status = {1}) AND ({2} OR area_id = ANY({3})) ORDER BY created_at DESC, id LIMIT 200", hasStatus, status, allAreas, areas).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<OfferView>> ActiveForAsync(Guid? areaId, DateTimeOffset now, CancellationToken ct = default)
    {
        var hasArea = areaId is not null; var area = areaId ?? Guid.Empty;
        return await db.Database.SqlQueryRaw<OfferView>(Select + " WHERE status = 'sent' AND starts_at <= {0} AND ends_at > {0} AND (area_id IS NULL OR ({1} AND area_id = {2})) ORDER BY ends_at, id", now, hasArea, area).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<OfferRecipient>> AudienceAsync(Guid? areaId, CancellationToken ct = default)
    {
        var hasArea = areaId is not null; var area = areaId ?? Guid.Empty;
        return await db.Database.SqlQuery<OfferRecipient>($"""
            SELECT p.id AS "PharmacyId", p.app_user_id AS "UserId", COALESCE(u.locale, 'en') AS "Locale", p.phone AS "Phone"
            FROM pharmacy p JOIN app_user u ON u.id = p.app_user_id
            WHERE p.active AND u.is_active AND (NOT {hasArea} OR p.area_id = {area}) ORDER BY p.id
            """).ToListAsync(ct);
    }

    public async Task<bool> MarkSentAsync(Guid id, int? smsCount, decimal? smsCost, DateTimeOffset now, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE offer SET status = 'sent', sent_at = {now}, sms_estimated_count = {smsCount}, sms_estimated_cost = {smsCost} WHERE id = {id} AND status = 'draft'", ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelAsync(Guid id, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE offer SET status = 'cancelled' WHERE id = {id} AND status <> 'cancelled'", ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }
}
