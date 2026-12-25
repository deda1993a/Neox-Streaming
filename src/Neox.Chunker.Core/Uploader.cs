using Neox.Shared;

namespace Neox.Chunker.Core;

/// <summary>Sends a chunked title to OneDrive. A run that was cut off continues where it stopped.</summary>
public sealed class Uploader(OneDriveClient drive)
{
    private const int ParallelUploads = 4;

    public async Task UploadAsync(string folder, string remoteRoot, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var remote = $"{remoteRoot.Trim('/')}/{Path.GetFileName(folder.TrimEnd('/', '\\'))}";
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => (Local: f, Name: Path.GetRelativePath(folder, f).Replace('\\', '/'), new FileInfo(f).Length))
            .ToList();
        var total = files.Sum(f => f.Length);
        var present = await ListExistingAsync(remote, files.Select(f => f.Name), ct);

        long done = 0;
        // The server looks for the manifest, so it goes last: a half-uploaded title never shows up.
        await Parallel.ForEachAsync(
            files.Where(f => f.Name != MediaManifest.FileName),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelUploads, CancellationToken = ct },
            async (file, token) =>
            {
                if (present.GetValueOrDefault(file.Name, -1) != file.Length)
                    await drive.UploadAsync(file.Local, $"{remote}/{file.Name}", token);
                progress?.Report((double)Interlocked.Add(ref done, file.Length) / total);
            });
        await drive.UploadAsync(Path.Combine(folder, MediaManifest.FileName), $"{remote}/{MediaManifest.FileName}", ct);
        progress?.Report(1);
    }

    private async Task<Dictionary<string, long>> ListExistingAsync(string remote, IEnumerable<string> names, CancellationToken ct)
    {
        var found = new Dictionary<string, long>();
        if (await drive.ListAsync(remote, ct) is not { } top)
            return found;
        foreach (var file in top.Where(e => !e.IsFolder))
            found[file.Name] = file.Size;
        foreach (var dir in names.Where(n => n.Contains('/')).Select(n => n[..n.IndexOf('/')]).Distinct())
        {
            if (!top.Any(e => e.IsFolder && e.Name == dir))
                continue;
            foreach (var file in await drive.ListAsync($"{remote}/{dir}", ct) ?? [])
                found[$"{dir}/{file.Name}"] = file.Size;
        }
        return found;
    }
}
