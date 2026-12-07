using AxilRep.Application.Admin;

namespace AxilRep.Application.Files;

/// <summary>
/// Stores uploaded files (receipts, invoices, decks, photos) and hands them back. The row in stored_file is the record, the bytes live in the blob store.
/// A file is first uploaded under the uploader (owner id = uploader) and then linked by the feature that uses it (expense, invoice, deck version ...).
/// It can be read by who uploaded it, or by holders of the permission that goes with its kind.
/// </summary>
public sealed class FileService(IFileStore store, IFileBlobStore blobs, FileStorageOptions options, TimeProvider clock)
{
    /// <summary>What may be uploaded and who, besides the uploader, may read it. A null permission list means any signed-in user.</summary>
    public static readonly IReadOnlyDictionary<string, string[]?> OwnerTypes = new Dictionary<string, string[]?>
    {
        ["expense_receipt"] = ["expenses.approve"],
        ["marketing_receipt"] = ["marketing.manage"],
        ["supplier_invoice"] = ["points.manage"],
        ["deck_version"] = null,
        ["visit_photo"] = ["pharmacy_stock.view", "field.manage"],
        ["visit_voice_note"] = ["field.manage"],
        ["visit_signature"] = ["field.manage"],
        ["delivery_pod"] = ["fulfilment.manage", "orders.desk"],
    };

    public static readonly IReadOnlySet<string> ContentTypes = new HashSet<string>
    {
        "image/jpeg", "image/png", "image/webp", "application/pdf",
        "audio/mp4", "audio/mpeg", "audio/aac", "audio/ogg", "audio/webm", "audio/x-m4a",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);

    public async Task<AdminResult<FileView>> UploadAsync(string? ownerType, string? fileName, string? contentType, long length, Stream content, FileCaller who, CancellationToken ct = default)
    {
        var kind = ownerType?.Trim().ToLowerInvariant();
        if (kind is null || !OwnerTypes.ContainsKey(kind)) return Fail<FileView>(AdminError.Invalid, "Unknown kind of file.");
        var type = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null || !ContentTypes.Contains(type)) return Fail<FileView>(AdminError.Invalid, "This kind of file is not accepted (images, PDF, audio, PowerPoint).");
        if (length <= 0) return Fail<FileView>(AdminError.Invalid, "The file is empty.");
        if (length > options.MaxBytes) return Fail<FileView>(AdminError.Invalid, $"The file is larger than {options.MaxBytes / (1024 * 1024)} MB.");

        var now = clock.GetUtcNow();
        var id = Guid.NewGuid();
        var key = $"{now:yyyy/MM}/{id:N}";
        await blobs.SaveAsync(key, content, ct);
        var name = CleanName(fileName);
        // the database fills the expiry from the company retention setting when it is left out; the placeholder is replaced by its trigger
        var info = new StoredFileInfo(id, kind, who.UserId, key, name, type, length, who.UserId, now, now.AddYears(2), null);
        try { await store.InsertAsync(info, ct); }
        catch { await blobs.DeleteAsync(key, CancellationToken.None); throw; }
        var saved = await store.GetAsync(id, ct) ?? info;
        return AdminResult<FileView>.Ok(View(saved));
    }

    public async Task<AdminResult<FileDownload>> DownloadAsync(Guid id, FileCaller who, CancellationToken ct = default)
    {
        var f = await store.GetAsync(id, ct);
        if (f is null || !MayRead(f, who)) return Fail<FileDownload>(AdminError.NotFound, "File not found.");
        if (f.PurgedAt is not null) return Fail<FileDownload>(AdminError.NotFound, "This file was removed after its retention period.");
        var s = await blobs.OpenAsync(f.StorageKey, ct);
        return s is null ? Fail<FileDownload>(AdminError.NotFound, "File not found.") : AdminResult<FileDownload>.Ok(new FileDownload(s, f.ContentType, f.OriginalName ?? $"{f.Id:N}", f.SizeBytes));
    }

    public async Task<AdminResult<FileView>> GetAsync(Guid id, FileCaller who, CancellationToken ct = default)
    {
        var f = await store.GetAsync(id, ct);
        return f is null || !MayRead(f, who) ? Fail<FileView>(AdminError.NotFound, "File not found.") : AdminResult<FileView>.Ok(View(f));
    }

    /// <summary>Removes the stored object of every file past its expiry and keeps the row as a record. Returns how many were removed.</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var n = 0;
        foreach (var f in await store.ExpiredAsync(now, Math.Clamp(options.RetentionBatch, 1, 1000), ct))
        {
            await blobs.DeleteAsync(f.StorageKey, ct);
            await store.MarkPurgedAsync(f.Id, now, ct);
            n++;
        }
        return n;
    }

    private static bool MayRead(StoredFileInfo f, FileCaller who)
    {
        if (f.UploadedBy == who.UserId) return true;
        if (!OwnerTypes.TryGetValue(f.OwnerType, out var perms)) return false;
        return perms is null || perms.Any(who.Permissions.Contains);
    }

    private static FileView View(StoredFileInfo f) => new(f.Id, f.OwnerType, f.OriginalName, f.ContentType, f.SizeBytes, f.CreatedAt, f.ExpiresAt);

    /// <summary>The name only (no folders), without control characters, at most 255 characters.</summary>
    public static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Replace('\\', '/');
        n = n[(n.LastIndexOf('/') + 1)..];
        n = new string(n.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (n.Length > 255) n = n[..255];
        return n.Length == 0 ? null : n;
    }
}
