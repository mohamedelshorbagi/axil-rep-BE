using AxilRep.Application.Admin;

namespace AxilRep.Application.Files;

/// <summary>Bound from the "Files" configuration section, set per company. Provider "local" keeps the bytes under Root on disk.</summary>
public sealed class FileStorageOptions
{
    public const string SectionName = "Files";
    public string Provider { get; set; } = "local";
    public string Root { get; set; } = "data/files";
    public long MaxBytes { get; set; } = 10 * 1024 * 1024;
    /// <summary>How often the retention job looks for files past their expiry. 0 turns it off.</summary>
    public int RetentionIntervalMinutes { get; set; } = 360;
    public int RetentionBatch { get; set; } = 200;
}

public sealed record StoredFileInfo(Guid Id, string OwnerType, Guid OwnerId, string StorageKey, string? OriginalName, string ContentType, long SizeBytes, Guid? UploadedBy, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? PurgedAt);
public sealed record FileView(Guid Id, string OwnerType, string? OriginalName, string ContentType, long SizeBytes, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);
public sealed record FileCaller(Guid UserId, IReadOnlyList<string> Permissions);
public sealed record FileDownload(Stream Content, string ContentType, string FileName, long SizeBytes);

public interface IFileBlobStore
{
    Task SaveAsync(string key, Stream content, CancellationToken ct = default);
    /// <summary>Null when the object is not there.</summary>
    Task<Stream?> OpenAsync(string key, CancellationToken ct = default);
    /// <summary>True when something was removed; removing what is already gone is not an error.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken ct = default);
}

public interface IFileStore
{
    Task<Guid> InsertAsync(StoredFileInfo f, CancellationToken ct = default);
    Task<StoredFileInfo?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<StoredFileInfo>> ExpiredAsync(DateTimeOffset now, int take, CancellationToken ct = default);
    Task MarkPurgedAsync(Guid id, DateTimeOffset at, CancellationToken ct = default);
}
