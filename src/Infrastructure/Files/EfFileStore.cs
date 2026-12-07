using AxilRep.Application.Files;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Files;

public sealed class EfFileStore(AxilDbContext db) : IFileStore
{
    private const string Select = """
        SELECT id AS "Id", owner_type AS "OwnerType", owner_id AS "OwnerId", storage_key AS "StorageKey", original_name AS "OriginalName", content_type AS "ContentType",
               size_bytes AS "SizeBytes", uploaded_by AS "UploadedBy", created_at AS "CreatedAt", expires_at AS "ExpiresAt", purged_at AS "PurgedAt"
        FROM stored_file
        """;

    /// <summary>Keeps the file for the company's retention setting (retention.files_years, 2 when missing or below 1).</summary>
    public async Task<Guid> InsertAsync(StoredFileInfo f, CancellationToken ct = default)
    {
        var raw = (await db.Database.SqlQueryRaw<string>("SELECT value #>> '{{}}' AS \"Value\" FROM company_setting WHERE key = 'retention.files_years' AND jsonb_typeof(value) = 'number'").ToListAsync(ct)).FirstOrDefault();
        var years = decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var y) && y >= 1 ? (int)Math.Floor(y) : 2;
        var expires = f.CreatedAt.AddYears(years);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO stored_file (id, owner_type, owner_id, storage_key, original_name, content_type, size_bytes, uploaded_by, created_at, expires_at)
            VALUES ({f.Id}, {f.OwnerType}, {f.OwnerId}, {f.StorageKey}, {f.OriginalName}, {f.ContentType}, {f.SizeBytes}, {f.UploadedBy}, {f.CreatedAt}, {expires})
            """, ct);
        return f.Id;
    }

    public async Task<StoredFileInfo?> GetAsync(Guid id, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<StoredFileInfo>(Select + " WHERE id = {0}", id).ToListAsync(ct)).SingleOrDefault();

    public async Task<IReadOnlyList<StoredFileInfo>> ExpiredAsync(DateTimeOffset now, int take, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<StoredFileInfo>(Select + " WHERE purged_at IS NULL AND expires_at <= {0} ORDER BY expires_at LIMIT {1}", now, take).ToListAsync(ct);

    public async Task MarkPurgedAsync(Guid id, DateTimeOffset at, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"UPDATE stored_file SET purged_at = {at} WHERE id = {id} AND purged_at IS NULL", ct);
}
