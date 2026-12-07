using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.OnBehalf;

public sealed class EfOnBehalfStore(AxilDbContext db) : IOnBehalfStore
{
    public async Task<OnBehalfPage> ListAsync(OnBehalfQuery q, IReadOnlyList<Guid>? areas, CancellationToken ct = default)
    {
        var all = areas is null; var list = areas?.ToArray() ?? []; var actions = OnBehalfService.Actions;
        const string from = """
            FROM audit_log a
            LEFT JOIN pharmacy p ON p.id = CASE WHEN a.action = ANY({0}) THEN (a.after_data ->> 'pharmacyId')::uuid END
            LEFT JOIN app_user u ON u.id = a.actor_user_id
            WHERE a.action = ANY({0}) AND ({1}::timestamptz IS NULL OR a.occurred_at >= {1}) AND ({2}::timestamptz IS NULL OR a.occurred_at < {2})
              AND ({3}::uuid IS NULL OR a.actor_user_id = {3}) AND ({4}::uuid IS NULL OR p.id = {4}) AND ({5} OR p.area_id = ANY({6}))
            """;
        object?[] p = [actions, q.From, q.To, q.ActorId, q.PharmacyId, all, list];
        var total = await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" """ + from, p).SingleAsync(ct);
        var items = await db.Database.SqlQueryRaw<OnBehalfEntry>("""
            SELECT a.id AS "Id", a.occurred_at AS "At", a.actor_user_id AS "ActorId", u.full_name AS "ActorName", a.action AS "Action", a.entity_id AS "EntityId", p.id AS "PharmacyId",
                   p.name AS "PharmacyName", a.on_behalf_of_user_id AS "OnBehalfOfUserId", a.after_data::text AS "DetailsJson"
            """ + " " + from, p).OrderByDescending(x => x.At).Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        return new OnBehalfPage(items, total);
    }
}
