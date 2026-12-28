using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Plans;

public sealed class EfPlanPointStore(AxilDbContext db) : IPlanPointStore
{
    public async Task<IReadOnlyList<PlanPoint>> PointsAsync(Guid repId, bool includePharmacies, CancellationToken ct = default)
    {
        var doctors = await db.Database.SqlQuery<PointRow>($"""
            SELECT d.id AS "Id", d.latitude::float8 AS "Latitude", d.longitude::float8 AS "Longitude"
            FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id AND d.active
            WHERE (a.rep_id = {repId} OR (is_field_manager({repId}) AND is_below(a.rep_id, {repId}))) AND a.ended_at IS NULL AND d.latitude IS NOT NULL AND d.longitude IS NOT NULL
            """).ToListAsync(ct);
        var result = doctors.Select(p => new PlanPoint(p.Id, true, p.Latitude, p.Longitude)).ToList();
        if (includePharmacies)
        {
            var pharmacies = await db.Database.SqlQuery<PointRow>($"""
                SELECT p.id AS "Id", p.latitude::float8 AS "Latitude", p.longitude::float8 AS "Longitude"
                FROM rep_linked_pharmacy l JOIN pharmacy p ON p.id = l.pharmacy_id AND p.active
                WHERE l.rep_id = {repId} AND p.latitude IS NOT NULL AND p.longitude IS NOT NULL
                """).ToListAsync(ct);
            result.AddRange(pharmacies.Select(p => new PlanPoint(p.Id, false, p.Latitude, p.Longitude)));
        }
        return result;
    }

    private sealed record PointRow(Guid Id, double Latitude, double Longitude);
}
