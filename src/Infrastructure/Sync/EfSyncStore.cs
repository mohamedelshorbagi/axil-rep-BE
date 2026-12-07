using AxilRep.Application.Sync;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Sync;

public sealed class EfSyncStore(AxilDbContext db) : ISyncStore
{
    public async Task<long> HeadAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<long>($"""SELECT coalesce(max(seq), 0)::bigint AS "Value" FROM sync_change""").SingleAsync(ct);

    public async Task<IReadOnlyList<ChangeEntry>> ChangesAsync(long since, long upTo, IReadOnlyCollection<string>? entities, int take, CancellationToken ct = default)
    {
        var all = entities is null; var list = entities?.ToArray() ?? [];
        return await db.Database.SqlQuery<ChangeEntry>($"""
            SELECT c.seq AS "Seq", c.entity AS "Entity", c.entity_id AS "EntityId", c.op AS "Op" FROM (
                SELECT DISTINCT ON (entity, entity_id) seq, entity, entity_id, op FROM sync_change
                WHERE seq > {since} AND seq <= {upTo} AND ({all} OR entity = ANY({list})) ORDER BY entity, entity_id, seq DESC
            ) c ORDER BY c.seq LIMIT {take}
            """).ToListAsync(ct);
    }

    public async Task<StoredOperation?> OperationAsync(Guid clientId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<StoredOperation>($"""SELECT user_id AS "UserId", kind AS "Kind", result::text AS "ResultJson" FROM client_operation WHERE client_id = {clientId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> SaveOperationAsync(Guid clientId, Guid userId, string kind, string? resultJson, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO client_operation (client_id, user_id, kind, result) VALUES ({clientId}, {userId}, {kind}, {resultJson}::jsonb) ON CONFLICT (client_id) DO NOTHING
            """, ct) > 0;
}
