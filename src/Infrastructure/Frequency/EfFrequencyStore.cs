using AxilRep.Application.Frequency;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Frequency;

public sealed class EfFrequencyStore(AxilDbContext db) : IFrequencyStore
{
    public async Task<IReadOnlyList<VisitCredit>> CreditsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<VisitCredit>($$"""
            WITH done AS (
                SELECT v.id, v.rep_id, v.doctor_id, {{VisitDays.Counted}} AS day,
                       1 + (SELECT count(DISTINCT p.user_id) FROM visit_participant p WHERE p.visit_id = v.id)::int AS type
                FROM visit v LEFT JOIN plan_item i ON i.id = v.plan_item_id
                WHERE v.status = 'completed' AND v.doctor_id IS NOT NULL),
            credit AS (
                SELECT d.id, d.rep_id AS user_id FROM done d
                UNION
                SELECT d.id, p.user_id FROM done d JOIN visit_participant p ON p.visit_id = d.id)
            SELECT d.id AS "VisitId", d.doctor_id AS "DoctorId", doc.full_name AS "DoctorName", c.user_id AS "UserId", d.type::int AS "Type"
            FROM credit c JOIN done d ON d.id = c.id JOIN doctor doc ON doc.id = d.doctor_id
            WHERE c.user_id = ANY({0}) AND d.day BETWEEN {1} AND {2}
            """, users, from, to).ToListAsync(ct);
}
