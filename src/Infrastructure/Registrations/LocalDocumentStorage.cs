using AxilRep.Application.Registrations;

namespace AxilRep.Infrastructure.Registrations;

/// <summary>Stores files under one root folder. Names are generated here, never taken from the client, and every path is checked to stay inside the root.</summary>
public sealed class LocalDocumentStorage(string root) : IDocumentStorage
{
    private readonly string _root = Path.GetFullPath(root);

    private string Resolve(string storageRef)
    {
        var full = Path.GetFullPath(Path.Combine(_root, storageRef.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Storage reference is outside the storage root");
        return full;
    }

    public async Task<string> SaveAsync(string folder, byte[] content, string extension, CancellationToken ct = default)
    {
        var storageRef = $"{folder.Trim('/')}/{Guid.NewGuid():N}.{extension.Trim('.')}";
        var path = Resolve(storageRef);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content, ct);
        return storageRef;
    }

    public Task<Stream?> OpenAsync(string storageRef, CancellationToken ct = default)
    {
        var path = Resolve(storageRef);
        return Task.FromResult<Stream?>(File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null);
    }

    public Task DeleteAsync(string storageRef, CancellationToken ct = default)
    {
        var path = Resolve(storageRef);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
