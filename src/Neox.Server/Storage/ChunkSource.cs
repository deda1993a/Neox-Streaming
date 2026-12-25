using Neox.Server.Data;
using Neox.Shared;

namespace Neox.Server.Storage;

/// <summary>The place where chunked titles live. Paths are relative to the library's root folder.</summary>
public interface IChunkSource
{
    /// <summary>Names of the folders in the library. Each one can hold a title.</summary>
    Task<List<string>> ListFoldersAsync(CancellationToken ct);

    /// <summary>Copies a file to the stream and returns its size.</summary>
    Task<long> CopyToAsync(string path, Stream target, CancellationToken ct);
}

/// <summary>Uses OneDrive or a folder on the server, whichever the admin has chosen.</summary>
public sealed class ChunkSource(SettingsStore settings, OneDriveClient drive) : IChunkSource
{
    public async Task<List<string>> ListFoldersAsync(CancellationToken ct)
    {
        var storage = settings.Get<StorageSettings>();
        if (storage.Kind == StorageKind.Folder)
        {
            if (!Directory.Exists(storage.LocalFolder))
                throw new DirectoryNotFoundException($"The folder {storage.LocalFolder} doesn't exist on the server.");
            return Directory.GetDirectories(storage.LocalFolder).Select(d => Path.GetFileName(d)!).ToList();
        }
        var entries = await drive.ListAsync(storage.OneDriveFolder, ct)
            ?? throw new DirectoryNotFoundException($"OneDrive has no folder {storage.OneDriveFolder}.");
        return entries.Where(e => e.IsFolder).Select(e => e.Name).ToList();
    }

    public async Task<long> CopyToAsync(string path, Stream target, CancellationToken ct)
    {
        var storage = settings.Get<StorageSettings>();
        var start = target.Position;
        if (storage.Kind == StorageKind.Folder)
        {
            await using var file = File.OpenRead(Path.Combine(storage.LocalFolder, path));
            await file.CopyToAsync(target, ct);
            return target.Position - start;
        }
        using var response = await drive.DownloadAsync($"{storage.OneDriveFolder}/{path}", ct);
        await response.Content.CopyToAsync(target, ct);
        var size = target.Position - start;
        if (response.Content.Headers.ContentLength is { } expected && expected != size)
            throw new IOException($"OneDrive sent {size} of {expected} bytes.");
        return size;
    }
}
