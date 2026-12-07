using AxilRep.Application.Admin;
using AxilRep.Application.Decks;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Decks;

public sealed class EfDeckStore(AxilDbContext db) : IDeckStore
{
    private const string DeckSelect = """
        SELECT d.id AS "Id", d.title AS "Title", d.line_id AS "LineId", d.active AS "Active", d.created_at AS "CreatedAt",
               (SELECT max(version_no) FROM deck_version v WHERE v.deck_id = d.id AND v.status = 'published') AS "LatestPublished",
               (SELECT max(version_no) FROM deck_version v WHERE v.deck_id = d.id AND v.status = 'draft') AS "DraftVersion"
        FROM deck d
        """;
    private const string VersionSelect = """
        SELECT id AS "Id", deck_id AS "DeckId", version_no AS "VersionNo", kind AS "Kind", file_id AS "FileId", slide_count AS "SlideCount", status AS "Status", published_at AS "PublishedAt", note AS "Note", created_at AS "CreatedAt"
        FROM deck_version
        """;
    private sealed class SlideRow { public int SlideNo { get; set; } public int Views { get; set; } public long Total { get; set; } }

    public async Task<bool> LineExistsAsync(Guid id, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product_line WHERE id = {id}""").SingleAsync(ct) > 0;

    public async Task<Guid> CreateDeckAsync(DeckInput i, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO deck (id, title, line_id, created_by) VALUES ({id}, {i.Title}, {i.LineId}, {by})", ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() })); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<DeckView?> GetDeckAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<DeckView>(DeckSelect + " WHERE d.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> UpdateDeckAsync(Guid id, string title, Guid? lineId, bool active, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE deck SET title = {title}, line_id = {lineId}, active = {active} WHERE id = {id}", ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<DeckView>> ListDecksAsync(bool activeOnly, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<DeckView>(DeckSelect + " WHERE ({0} = false OR (d.active AND EXISTS (SELECT 1 FROM deck_version v WHERE v.deck_id = d.id AND v.status = 'published'))) ORDER BY d.title, d.id", activeOnly).ToListAsync(ct);

    public async Task<IReadOnlyList<DeckVersionView>> VersionsAsync(Guid deckId, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<DeckVersionView>(VersionSelect + " WHERE deck_id = {0} ORDER BY version_no DESC", deckId).ToListAsync(ct);

    public async Task<bool> FileUsableAsync(Guid fileId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f WHERE f.id = {fileId} AND f.purged_at IS NULL AND NOT EXISTS (SELECT 1 FROM deck_version v WHERE v.file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<Guid?> AddVersionAsync(Guid deckId, string kind, Guid fileId, int? slides, string? note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            // the deck row is locked so two managers adding at once get different numbers
            await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM deck WHERE id = {deckId} FOR UPDATE""").SingleAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO deck_version (id, deck_id, version_no, kind, file_id, slide_count, note, created_by)
                VALUES ({id}, {deckId}, COALESCE((SELECT max(version_no) FROM deck_version WHERE deck_id = {deckId}), 0) + 1, {kind}, {fileId}, {slides}, {note}, {by})
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return null; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<DeckVersionView?> GetVersionAsync(Guid versionId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<DeckVersionView>(VersionSelect + " WHERE id = {0}", versionId).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<PublishOutcome> PublishAsync(Guid versionId, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE deck_version SET status = 'published', published_at = now(), published_by = {by} WHERE id = {versionId} AND status = 'draft'", ct);
        if (n == 0)
            return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM deck_version WHERE id = {versionId}""").SingleAsync(ct) > 0 ? PublishOutcome.NotDraft : PublishOutcome.NotFound;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return PublishOutcome.Ok;
    }

    public async Task<bool> DeleteDraftAsync(Guid versionId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"DELETE FROM deck_version WHERE id = {versionId} AND status = 'draft'", ct);
        if (n == 0) return false;
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<ManifestItem>> ManifestAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<ManifestItem>($"""
            SELECT d.id AS "DeckId", d.title AS "Title", d.line_id AS "LineId", v.id AS "VersionId", v.version_no AS "VersionNo", v.kind AS "Kind", v.file_id AS "FileId",
                   f.size_bytes AS "FileSizeBytes", f.content_type AS "ContentType", v.slide_count AS "SlideCount", v.published_at AS "PublishedAt"
            FROM deck d
            JOIN LATERAL (SELECT * FROM deck_version x WHERE x.deck_id = d.id AND x.status = 'published' ORDER BY x.version_no DESC LIMIT 1) v ON true
            JOIN stored_file f ON f.id = v.file_id
            WHERE d.active ORDER BY d.title, d.id
            """).ToListAsync(ct);

    public async Task<bool> RepOwnsVisitAsync(Guid repId, Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM visit WHERE id = {visitId} AND rep_id = {repId}""").SingleAsync(ct) > 0;

    public async Task<UsageStore> AddUsageAsync(Guid repId, UsageEventInput e, CancellationToken ct = default)
    {
        var n = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO slide_usage_event (visit_id, deck_version_id, slide_no, seconds, shown_at, client_event_id)
            VALUES ({e.VisitId}, {e.DeckVersionId}, {e.SlideNo}, {e.Seconds}, {e.ShownAt}, {e.ClientEventId}) ON CONFLICT (client_event_id) DO NOTHING
            """, ct);
        return n > 0 ? UsageStore.Inserted : UsageStore.Duplicate;
    }

    public async Task<UsageReport> UsageAsync(Guid deckId, int? versionNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        var hasV = versionNo is not null; var vn = versionNo ?? 0;
        var hasFrom = from is not null; var f = from ?? DateTimeOffset.MinValue;
        var hasTo = to is not null; var t = to ?? DateTimeOffset.MaxValue;
        var rows = await db.Database.SqlQuery<SlideRow>($"""
            SELECT u.slide_no AS "SlideNo", count(*)::int AS "Views", COALESCE(sum(u.seconds), 0)::bigint AS "Total"
            FROM slide_usage_event u JOIN deck_version v ON v.id = u.deck_version_id
            WHERE v.deck_id = {deckId} AND (NOT {hasV} OR v.version_no = {vn}) AND (NOT {hasFrom} OR COALESCE(u.shown_at, u.created_at) >= {f}) AND (NOT {hasTo} OR COALESCE(u.shown_at, u.created_at) < {t})
            GROUP BY u.slide_no ORDER BY u.slide_no
            """).ToListAsync(ct);
        return new UsageReport(deckId, versionNo, rows.Select(r => new SlideUsage(r.SlideNo, r.Views, r.Total, Math.Round((double)r.Total / r.Views, 1))).ToList());
    }
}
