using System.Collections.Concurrent;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Storage;
using Neox.Server.Tv;
using Neox.Shared;

namespace Neox.Server.Services;

public sealed record MediaEntry(int Id, string Folder, string Title, MediaManifest Manifest)
{
    /// <summary>Every file that the player may ask for.</summary>
    public IReadOnlySet<string> Files { get; } = new[] { Manifest.Video }.Cast<ChunkedTrack>().Concat(Manifest.Audio)
        .SelectMany(t => t.Segments.Select(s => s.File).Append(t.InitFile))
        .Concat(Manifest.Subtitles.Select(s => s.PlayerFile).OfType<string>())
        .ToHashSet();

    /// <summary>Where each chunk sits in its track.</summary>
    public IReadOnlyDictionary<string, (ChunkedTrack Track, int Index)> Chunks { get; } = new[] { Manifest.Video }.Cast<ChunkedTrack>().Concat(Manifest.Audio)
        .SelectMany(t => t.Segments.Select((s, i) => (s.File, Place: (t, i))))
        .ToDictionary(c => c.File, c => c.Place);

    /// <summary>When each video chunk starts, in the times of the chunks, with the end of the last one added.</summary>
    public double[] VideoStarts { get; } = Streaming.PiecePlanner.Starts(Manifest.Video, Manifest.TimeOffset);

    public ChunkedTrack? Track(string id) =>
        id == Manifest.Video.Id ? Manifest.Video : Manifest.Audio.FirstOrDefault(a => a.Id == id);
}

public sealed record ScanState(bool Running, string Message, IReadOnlyList<string> Problems, IReadOnlyList<int> Missing);

/// <summary>The titles of the library, as far as the channel for outside players needs them.</summary>
public interface ITitles
{
    /// <summary>A title with its manifest, or null when the library doesn't have it.</summary>
    Task<MediaEntry?> GetAsync(int id, CancellationToken ct = default);
}

/// <summary>Finds new titles in the storage and hands out their manifests.</summary>
public sealed class Library(IDbContextFactory<NeoxDb> factory, IChunkSource source, TvSchedule schedule, ActivityGate gate, ILogger<Library> logger) : ITitles
{
    private const int MaxManifestBytes = 20_000_000;
    private const int MaxPosterBytes = 2_000_000;

    private readonly ConcurrentDictionary<int, MediaEntry> _entries = new();
    private readonly Lock _lock = new();

    public ScanState Scan { get; private set; } = new(false, "", [], []);

    public async Task<MediaEntry?> GetAsync(int id, CancellationToken ct = default)
    {
        if (_entries.TryGetValue(id, out var entry))
            return entry;
        await using var db = await factory.CreateDbContextAsync(ct);
        var media = await db.Media.AsNoTracking().Include(m => m.Series).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (media is null)
            return null;
        return _entries[id] = new MediaEntry(id, media.Folder, media.FullTitle, MediaManifest.Parse(media.ManifestJson));
    }

    /// <summary>Call after a title was changed or removed.</summary>
    public void Forget(int id) => _entries.TryRemove(id, out _);

    /// <summary>Starts a scan in the background, unless one is running.</summary>
    public void StartScan()
    {
        lock (_lock)
        {
            if (Scan.Running)
                return;
            Scan = new ScanState(true, "Looking for new titles", [], []);
        }
        _ = Task.Run(async () =>
        {
            // A scan reads from the storage, so like every download it stops once nobody is logged in.
            try { Scan = await ScanAsync(gate.Enter()); }
            catch (Exception e) when (e is NobodyOnlineException or OperationCanceledException)
            {
                Scan = new ScanState(false, "The scan stopped, because nobody is logged in any more.", [], []);
            }
            catch (Exception e)
            {
                logger.LogError(e, "The library scan failed");
                Scan = new ScanState(false, $"The scan failed. {e.Message}", [], []);
            }
        });
    }

    public async Task<ScanState> ScanAsync(CancellationToken ct)
    {
        var folders = await source.ListFoldersAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var known = await db.Media.Select(m => new { m.Id, m.Folder, m.Key }).ToListAsync(ct);
        var knownFolders = known.Select(m => m.Folder).ToHashSet();
        var keys = known.Select(m => m.Key).ToHashSet();
        var problems = new List<string>();
        var added = 0;

        var fresh = folders.Where(f => !knownFolders.Contains(f)).Order().ToList();
        foreach (var (folder, i) in fresh.Select((f, i) => (f, i)))
        {
            Scan = Scan with { Message = $"Reading title {i + 1} of {fresh.Count}" };
            try
            {
                var manifest = MediaManifest.Parse(Encoding.UTF8.GetString(await ReadAsync($"{folder}/{MediaManifest.FileName}", MaxManifestBytes, ct)));
                if (!keys.Add(manifest.Id))
                {
                    problems.Add($"{folder}: this title is already in the library.");
                    continue;
                }
                await AddAsync(db, folder, manifest, ct);
                added++;
            }
            catch (FileNotFoundException)
            {
                problems.Add($"{folder}: no manifest yet. The upload may still be running.");
            }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
            {
                problems.Add($"{folder}: the manifest can't be read. {e.Message}");
            }
        }
        if (added > 0)
            await schedule.RebuildAsync(ct);

        var present = folders.ToHashSet();
        var missing = known.Where(m => !present.Contains(m.Folder)).Select(m => m.Id).ToList();
        var message = added switch { 0 => "No new titles.", 1 => "1 title added.", _ => $"{added} titles added." };
        return new ScanState(false, message, problems, missing);
    }

    private async Task AddAsync(NeoxDb db, string folder, MediaManifest manifest, CancellationToken ct)
    {
        Series? series = null;
        if (!string.IsNullOrWhiteSpace(manifest.Series))
        {
            var name = manifest.Series.Trim();
            series = await db.Series.FirstOrDefaultAsync(s => s.Name.ToLower() == name.ToLower(), ct) ?? new Series { Name = name };
        }
        byte[]? poster = null;
        if (manifest.Poster is { } file)
        {
            try { poster = await ReadAsync($"{folder}/{file}", MaxPosterBytes, ct); }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException) { }
        }
        db.Media.Add(new Media
        {
            Key = manifest.Id,
            Folder = folder,
            Title = manifest.Title,
            Description = manifest.Description,
            Year = manifest.Year,
            Series = series,
            Season = manifest.Season ?? (series is null ? 0 : 1),
            Episode = manifest.Episode ?? 0,
            DurationSeconds = manifest.Duration,
            Poster = poster,
            ManifestJson = manifest.ToJson(),
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task<byte[]> ReadAsync(string path, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        try { await source.CopyToAsync(path, buffer, ct); }
        catch (DirectoryNotFoundException) { throw new FileNotFoundException(path); }
        if (buffer.Length > limit)
            throw new InvalidDataException("The file is too large.");
        logger.LogInformation("Read {Path} for the library: {Bytes} bytes", path, buffer.Length);
        return buffer.ToArray();
    }
}
