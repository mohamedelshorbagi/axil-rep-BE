using AxilRep.Application.Admin;
using AxilRep.Application.Files;
using AxilRep.Infrastructure.Files;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Tests;

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeFileStore : IFileStore
{
    public Dictionary<Guid, StoredFileInfo> Rows { get; } = [];
    public Task<Guid> InsertAsync(StoredFileInfo f, CancellationToken ct = default) { Rows[f.Id] = f; return Task.FromResult(f.Id); }
    public Task<StoredFileInfo?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Rows.GetValueOrDefault(id));
    public Task<IReadOnlyList<StoredFileInfo>> ExpiredAsync(DateTimeOffset now, int take, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StoredFileInfo>>(Rows.Values.Where(r => r.PurgedAt is null && r.ExpiresAt <= now).Take(take).ToList());
    public Task MarkPurgedAsync(Guid id, DateTimeOffset at, CancellationToken ct = default) { Rows[id] = Rows[id] with { PurgedAt = at }; return Task.CompletedTask; }
}

internal sealed class FakeBlobStore : IFileBlobStore
{
    public Dictionary<string, byte[]> Objects { get; } = [];
    public Task SaveAsync(string key, Stream content, CancellationToken ct = default) { using var m = new MemoryStream(); content.CopyTo(m); Objects[key] = m.ToArray(); return Task.CompletedTask; }
    public Task<Stream?> OpenAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(Objects.TryGetValue(key, out var b) ? new MemoryStream(b) : null);
    public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(Objects.Remove(key));
}

public class FileServiceTests
{
    private readonly FakeFileStore _store = new(); private readonly FakeBlobStore _blobs = new(); private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly FileService _svc;
    private readonly FileCaller _rep = new(Guid.NewGuid(), []);
    public FileServiceTests() { _svc = new FileService(_store, _blobs, new FileStorageOptions { MaxBytes = 1000 }, _clock); }

    private Task<AdminResult<FileView>> Up(string? kind = "expense_receipt", string? type = "image/jpeg", int size = 10, string? name = "r.jpg", FileCaller? who = null) =>
        _svc.UploadAsync(kind, name, type, size, new MemoryStream(new byte[Math.Max(size, 0)]), who ?? _rep);

    [Fact]
    public async Task An_upload_is_kept_under_the_uploader_and_gets_an_expiry()
    {
        var r = await Up();
        Assert.True(r.Succeeded);
        var row = _store.Rows[r.Value!.Id];
        Assert.Equal(_rep.UserId, row.OwnerId);
        Assert.Equal(_rep.UserId, row.UploadedBy);
        Assert.Equal("expense_receipt", row.OwnerType);
        Assert.Single(_blobs.Objects);
        Assert.StartsWith("2026/12/", row.StorageKey);
    }

    [Theory]
    [InlineData(null, "image/jpeg", 10)]
    [InlineData("nope", "image/jpeg", 10)]
    [InlineData("expense_receipt", "text/html", 10)]
    [InlineData("expense_receipt", "image/svg+xml", 10)]
    [InlineData("expense_receipt", null, 10)]
    [InlineData("expense_receipt", "image/jpeg", 0)]
    [InlineData("expense_receipt", "image/jpeg", 1001)]
    public async Task Bad_uploads_are_refused_and_store_nothing(string? kind, string? type, int size)
    {
        var r = await Up(kind, type, size);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_blobs.Objects);
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task The_content_type_parameters_are_ignored_and_the_name_is_cleaned()
    {
        var r = await Up(type: "Image/JPEG; charset=x", name: "..\\..\\evil/\u0007name.jpg");
        Assert.True(r.Succeeded);
        Assert.Equal("image/jpeg", r.Value!.ContentType);
        Assert.Equal("name.jpg", r.Value.OriginalName);
        Assert.Equal("a.pdf", FileService.CleanName("C:\\x\\a.pdf"));
        Assert.Null(FileService.CleanName("  "));
        Assert.Equal(255, FileService.CleanName(new string('a', 300))!.Length);
    }

    [Fact]
    public async Task The_object_is_removed_when_the_record_cannot_be_saved()
    {
        var blobs = new FakeBlobStore();
        var svc = new FileService(new ThrowingStore(), blobs, new FileStorageOptions(), _clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.UploadAsync("expense_receipt", "a.jpg", "image/jpeg", 3, new MemoryStream(new byte[3]), _rep));
        Assert.Empty(blobs.Objects);
    }

    private sealed class ThrowingStore : IFileStore
    {
        public Task<Guid> InsertAsync(StoredFileInfo f, CancellationToken ct = default) => throw new InvalidOperationException("db down");
        public Task<StoredFileInfo?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult<StoredFileInfo?>(null);
        public Task<IReadOnlyList<StoredFileInfo>> ExpiredAsync(DateTimeOffset now, int take, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StoredFileInfo>>([]);
        public Task MarkPurgedAsync(Guid id, DateTimeOffset at, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_uploader_and_the_holders_of_the_kinds_permission_can_read_but_nobody_else()
    {
        var id = (await Up()).Value!.Id;
        Assert.True((await _svc.DownloadAsync(id, _rep)).Succeeded);
        Assert.True((await _svc.DownloadAsync(id, new FileCaller(Guid.NewGuid(), ["expenses.approve"]))).Succeeded);
        Assert.Equal(AdminError.NotFound, (await _svc.DownloadAsync(id, new FileCaller(Guid.NewGuid(), ["points.manage"]))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(id, new FileCaller(Guid.NewGuid(), []))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.DownloadAsync(Guid.NewGuid(), _rep)).Error);
    }

    [Fact]
    public async Task A_deck_file_can_be_read_by_any_signed_in_user()
    {
        var id = (await Up("deck_version", "application/pdf")).Value!.Id;
        Assert.True((await _svc.DownloadAsync(id, new FileCaller(Guid.NewGuid(), []))).Succeeded);
    }

    [Fact]
    public async Task The_download_returns_the_bytes_type_and_name()
    {
        var r = await _svc.UploadAsync("supplier_invoice", "inv.pdf", "application/pdf", 3, new MemoryStream([1, 2, 3]), _rep);
        var d = (await _svc.DownloadAsync(r.Value!.Id, _rep)).Value!;
        Assert.Equal("application/pdf", d.ContentType);
        Assert.Equal("inv.pdf", d.FileName);
        using var m = new MemoryStream(); await d.Content.CopyToAsync(m);
        Assert.Equal([1, 2, 3], m.ToArray());
    }

    [Fact]
    public async Task Retention_removes_the_object_of_expired_files_once_and_keeps_the_record()
    {
        var a = (await Up()).Value!.Id; var b = (await Up()).Value!.Id;
        _store.Rows[a] = _store.Rows[a] with { ExpiresAt = _clock.Now.AddDays(-1) };
        Assert.Equal(1, await _svc.PurgeExpiredAsync());
        Assert.Equal(0, await _svc.PurgeExpiredAsync());
        Assert.NotNull(_store.Rows[a].PurgedAt);
        Assert.Null(_store.Rows[b].PurgedAt);
        Assert.Single(_blobs.Objects);
        Assert.Equal(AdminError.NotFound, (await _svc.DownloadAsync(a, _rep)).Error);
        Assert.True((await _svc.DownloadAsync(b, _rep)).Succeeded);
    }
}

public class LocalFileBlobStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "axil-files-" + Guid.NewGuid().ToString("N"));
    private LocalFileBlobStore Store => new(new FileStorageOptions { Root = _root });
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public async Task Saves_reads_and_deletes_an_object()
    {
        await Store.SaveAsync("2026/12/a", new MemoryStream([9, 8, 7]));
        await using (var s = (await Store.OpenAsync("2026/12/a"))!) { using var m = new MemoryStream(); await s.CopyToAsync(m); Assert.Equal([9, 8, 7], m.ToArray()); }
        Assert.True(await Store.DeleteAsync("2026/12/a"));
        Assert.False(await Store.DeleteAsync("2026/12/a"));
        Assert.Null(await Store.OpenAsync("2026/12/a"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    [InlineData("/etc/passwd")]
    public async Task A_key_that_leaves_the_root_is_refused(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SaveAsync(key, new MemoryStream([1])));
        Assert.Throws<ArgumentException>(() => Store.OpenAsync(key).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task An_existing_key_is_never_overwritten()
    {
        await Store.SaveAsync("k", new MemoryStream([1]));
        await Assert.ThrowsAsync<IOException>(() => Store.SaveAsync("k", new MemoryStream([2])));
    }
}

public class EfFileStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);

    [PgFact]
    public async Task A_file_is_stored_with_the_retention_expiry_listed_when_expired_and_marked_purged()
    {
        await using var db = NewDb();
        var store = new EfFileStore(db);
        var id = Guid.NewGuid(); var owner = Guid.NewGuid(); var created = DateTimeOffset.UtcNow.AddDays(-1);
        await store.InsertAsync(new StoredFileInfo(id, "expense_receipt", owner, $"t/{id:N}", "r.jpg", "image/jpeg", 12, null, created, created, null));
        var got = (await store.GetAsync(id))!;
        Assert.Equal("r.jpg", got.OriginalName);
        Assert.True(got.ExpiresAt > created.AddYears(1));
        Assert.DoesNotContain(await store.ExpiredAsync(DateTimeOffset.UtcNow, 1000), f => f.Id == id);
        Assert.Contains(await store.ExpiredAsync(got.ExpiresAt.AddSeconds(1), 100000), f => f.Id == id);
        await store.MarkPurgedAsync(id, DateTimeOffset.UtcNow);
        Assert.NotNull((await store.GetAsync(id))!.PurgedAt);
        Assert.DoesNotContain(await store.ExpiredAsync(got.ExpiresAt.AddSeconds(1), 100000), f => f.Id == id);
        Assert.Null(await store.GetAsync(Guid.NewGuid()));
    }
}
