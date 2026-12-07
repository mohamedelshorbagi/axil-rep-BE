using AxilRep.Application.Admin;
using AxilRep.Application.Suggestions;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace AxilRep.Infrastructure.Suggestions;

public sealed class EfDataSuggestionStore(AxilDbContext db) : IDataSuggestionStore
{
    private const string Select = """
        SELECT s.id AS "Id", s.entity_type AS "EntityType", s.entity_id AS "EntityId",
               coalesce(CASE s.entity_type WHEN 'doctor' THEN (SELECT full_name FROM doctor WHERE id = s.entity_id) ELSE (SELECT name FROM pharmacy WHERE id = s.entity_id) END, '') AS "EntityName",
               s.changes::text AS "ChangesJson", s.note AS "Note", s.proposed_by AS "ProposedBy", u.full_name AS "ProposedByName", s.status AS "Status", s.reviewed_by AS "ReviewedBy",
               s.reviewed_at AS "ReviewedAt", s.reject_reason AS "RejectReason", s.created_at AS "CreatedAt"
        FROM master_data_suggestion s JOIN app_user u ON u.id = s.proposed_by
        """;

    public async Task<EntityInfo?> EntityAsync(string type, Guid id, CancellationToken ct = default)
    {
        var rows = type == "doctor"
            ? await db.Database.SqlQuery<EntityInfo>($"""SELECT id AS "Id", full_name AS "Name", area_id AS "AreaId", active AS "Active", to_jsonb(d)::text AS "CurrentJson" FROM doctor d WHERE id = {id}""").ToListAsync(ct)
            : await db.Database.SqlQuery<EntityInfo>($"""SELECT id AS "Id", name AS "Name", area_id AS "AreaId", active AS "Active", to_jsonb(p)::text AS "CurrentJson" FROM pharmacy p WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> RepMayWorkWithAsync(Guid repId, string type, Guid id, CancellationToken ct = default) => type == "doctor"
        ? await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM doctor_assignment WHERE rep_id = {repId} AND doctor_id = {id} AND ended_at IS NULL""").SingleAsync(ct) > 0
        : await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pharmacy p WHERE p.id = {id} AND (
                EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = {repId} AND ra.ended_at IS NULL AND ra.area_id = p.area_id)
                OR EXISTS (SELECT 1 FROM doctor_pharmacy dp JOIN doctor_assignment a ON a.doctor_id = dp.doctor_id AND a.ended_at IS NULL WHERE dp.pharmacy_id = p.id AND a.rep_id = {repId}))
            """).SingleAsync(ct) > 0;

    public async Task<bool> RefExistsAsync(string kind, Guid id, CancellationToken ct = default) => kind == "specialty"
        ? await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM specialty WHERE id = {id}""").SingleAsync(ct) > 0
        : await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM customer_class WHERE id = {id} AND kind = 'doctor'""").SingleAsync(ct) > 0;

    public async Task<Guid?> ByClientIdAsync(Guid clientId, Guid proposer, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM master_data_suggestion WHERE client_suggestion_id = {clientId} AND proposed_by = {proposer}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid> CreateAsync(string type, Guid entityId, string changesJson, string? note, Guid by, Guid? clientId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO master_data_suggestion (id, entity_type, entity_id, changes, note, proposed_by, client_suggestion_id)
            VALUES ({id}, {type}, {entityId}, {changesJson}::jsonb, {note}, {by}, {clientId})
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<SuggestionRow?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<SuggestionRow>(Select + " WHERE s.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<(IReadOnlyList<SuggestionRow> Items, int Total)> ListAsync(SuggestionQuery q, SuggestionFilter f, CancellationToken ct = default)
    {
        var allAreas = f.Areas is null; var areas = f.Areas?.ToArray() ?? [];
        const string where = """
            WHERE ({0}::text IS NULL OR s.entity_type = {0}) AND ({1}::text IS NULL OR s.status = {1}) AND ({2}::uuid IS NULL OR s.entity_id = {2}) AND ({3}::uuid IS NULL OR s.proposed_by = {3})
              AND ({4} OR (CASE s.entity_type WHEN 'doctor' THEN (SELECT area_id FROM doctor WHERE id = s.entity_id) ELSE (SELECT area_id FROM pharmacy WHERE id = s.entity_id) END) = ANY({5}))
            """;
        object?[] p = [q.EntityType, q.Status, q.EntityId, f.OnlyProposer, allAreas, areas];
        var total = await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM master_data_suggestion s """ + where, p).SingleAsync(ct);
        var items = await db.Database.SqlQueryRaw<SuggestionRow>(Select + " " + where, p).OrderByDescending(x => x.CreatedAt).Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        return (items, total);
    }

    // type of each field a suggestion may change (the service allows only these; the column name is taken from this fixed list)
    private static readonly Dictionary<string, NpgsqlDbType> Types = new()
    {
        ["full_name"] = NpgsqlDbType.Text, ["name"] = NpgsqlDbType.Text, ["owner_name"] = NpgsqlDbType.Text, ["title"] = NpgsqlDbType.Text, ["phone"] = NpgsqlDbType.Text,
        ["clinic_address"] = NpgsqlDbType.Text, ["address"] = NpgsqlDbType.Text, ["specialty_id"] = NpgsqlDbType.Uuid, ["class_id"] = NpgsqlDbType.Uuid,
        ["patients_per_week"] = NpgsqlDbType.Integer, ["is_prescriber"] = NpgsqlDbType.Boolean, ["latitude"] = NpgsqlDbType.Numeric, ["longitude"] = NpgsqlDbType.Numeric
    };

    public async Task<ReviewOutcome> ReviewAsync(Guid id, bool approve, Guid by, string? reason, IReadOnlyDictionary<string, object?> apply, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Database.SqlQueryRaw<SuggestionRow>(Select + " WHERE s.id = {0} FOR UPDATE OF s", id).ToListAsync(ct);
        if (rows.Count == 0) return ReviewOutcome.NotFound;
        var s = rows[0];
        if (s.Status != "pending") return ReviewOutcome.NotPending;
        var status = approve ? "approved" : "rejected"; var why = approve ? null : reason;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE master_data_suggestion SET status = {status}, reviewed_by = {by}, reviewed_at = now(), reject_reason = {why} WHERE id = {id}
            """, ct);
        if (approve && apply.Count > 0)
        {
            var table = s.EntityType == "doctor" ? "doctor" : "pharmacy";
            var ps = new List<NpgsqlParameter>(); var sets = new List<string>();
            foreach (var (col, val) in apply)
            {
                var prm = new NpgsqlParameter($"p{ps.Count}", Types[col]) { Value = val ?? DBNull.Value };
                ps.Add(prm); sets.Add($"{col} = @{prm.ParameterName}");
            }
            ps.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = s.EntityId });
            try { await db.Database.ExecuteSqlRawAsync($"UPDATE {table} SET {string.Join(", ", sets)} WHERE id = @id", ps, ct); }
            catch (Exception ex) when (ex is DbUpdateException or PostgresException || ex.InnerException is PostgresException)
            {
                await tx.RollbackAsync(ct);
                return ReviewOutcome.ApplyFailed;
            }
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return ReviewOutcome.Ok;
    }

    public async Task<string?> LocaleAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<string>($"""SELECT locale AS "Value" FROM app_user WHERE id = {userId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<string> NextCodeAsync(string type, CancellationToken ct = default) => type == "doctor"
        ? await db.Database.SqlQuery<string>($"""SELECT next_doctor_code() AS "Value" """).SingleAsync(ct)
        : await db.Database.SqlQuery<string>($"""SELECT next_pharmacy_code() AS "Value" """).SingleAsync(ct);
}
