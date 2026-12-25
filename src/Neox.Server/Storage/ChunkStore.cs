using System.Collections.Concurrent;
using System.Diagnostics;
using Neox.Server.Data;

namespace Neox.Server.Storage;

/// <param name="Keep">Keep the chunk for quick jumps, instead of dropping it soon after it was used.</param>
/// <param name="ViaStreamLink">The chunk is for an outside player on the user's stream link.</param>
public sealed record ChunkRequest(
    int UserId, string UserName, int MediaId, string MediaTitle, string Folder, string File, bool Keep, DownloadReason Reason, bool ViaStreamLink = false);

public interface IDownloadLogger
{
    void Log(DownloadLog entry);
}

/// <summary>
/// Hands out chunks. A chunk that isn't on the server yet is downloaded from the storage, once,
/// however many viewers ask for it. Chunks are only kept for a short time and up to a size limit.
/// </summary>
public sealed class ChunkStore
{
    /// <summary>Long enough for viewers who watch the same programme to share one download.</summary>
    public static readonly TimeSpan ShortStay = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<Entry>>> _downloads = new();
    private readonly IChunkSource _source;
    private readonly ActivityGate _gate;
    private readonly IDownloadLogger _log;
    private readonly Func<CacheSettings> _settings;
    private readonly TimeProvider _time;
    private readonly string _root;

    public ChunkStore(IChunkSource source, ActivityGate gate, IDownloadLogger log, Func<CacheSettings> settings, TimeProvider time, string root)
    {
        (_source, _gate, _log, _settings, _time, _root) = (source, gate, log, settings, time, root);
        if (Directory.Exists(root))
            Directory.Delete(root, true);
        Directory.CreateDirectory(root);
    }

    public long TotalBytes => _entries.Values.Sum(e => e.Size);
    public int Count => _entries.Count;

    public bool Contains(string folder, string file) => _entries.ContainsKey($"{folder}/{file}");

    public async Task<FileStream> OpenAsync(ChunkRequest request, CancellationToken ct)
    {
        while (true)
        {
            var entry = await EnsureAsync(request, ct);
            try
            {
                // Sharing delete lets the clean-up remove a chunk while a slow viewer still reads it.
                return new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
            }
            catch (FileNotFoundException)
            {
                _entries.TryRemove(KeyValuePair.Create($"{request.Folder}/{request.File}", entry));
            }
        }
    }

    /// <summary>Makes sure that the chunk is on the server.</summary>
    public async Task<Entry> EnsureAsync(ChunkRequest request, CancellationToken ct)
    {
        var key = $"{request.Folder}/{request.File}";
        if (!_entries.TryGetValue(key, out var entry))
        {
            // The download isn't tied to this one viewer, because others may be waiting for it too.
            var download = _downloads.GetOrAdd(key, _ => new Lazy<Task<Entry>>(() => DownloadAsync(key, request)));
            entry = await download.Value.WaitAsync(ct);
        }
        var now = _time.GetUtcNow();
        entry.LastUsed = now;
        var until = now + (request.Keep ? TimeSpan.FromHours(_settings().KeepHours) : ShortStay);
        if (until > entry.KeepUntil)
            entry.KeepUntil = until;
        return entry;
    }

    /// <summary>Removes chunks whose time is up, then the least recently used ones above the size limit.</summary>
    public void CleanUp()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, entry) in _entries)
        {
            if (entry.KeepUntil <= now)
                Remove(key, entry);
        }
        TrimToLimit();
    }

    public void Clear()
    {
        foreach (var (key, entry) in _entries)
            Remove(key, entry);
    }

    private void TrimToLimit()
    {
        var limit = (long)(_settings().MaxGigabytes * 1_000_000_000);
        var total = TotalBytes;
        if (total <= limit)
            return;
        foreach (var (key, entry) in _entries.OrderBy(e => e.Value.LastUsed).ToList())
        {
            if (total <= limit)
                break;
            Remove(key, entry);
            total -= entry.Size;
        }
    }

    private void Remove(string key, Entry entry)
    {
        if (_entries.TryRemove(KeyValuePair.Create(key, entry)))
            TryDelete(entry.Path);
    }

    private async Task<Entry> DownloadAsync(string key, ChunkRequest request)
    {
        await Task.Yield();
        if (_entries.TryGetValue(key, out var present))
        {
            // Another download finished just before this one was added.
            _downloads.TryRemove(key, out _);
            return present;
        }
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var watch = Stopwatch.StartNew();
        var log = new DownloadLog
        {
            At = _time.GetUtcNow().UtcDateTime,
            UserId = request.UserId,
            UserName = request.UserName,
            MediaId = request.MediaId,
            Title = request.MediaTitle,
            File = request.File,
            Reason = request.Reason,
            ViaStreamLink = request.ViaStreamLink,
        };
        try
        {
            var online = _gate.Enter();
            try
            {
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                    log.Bytes = await _source.CopyToAsync(key, file, online);
            }
            catch (OperationCanceledException) when (online.IsCancellationRequested)
            {
                throw new NobodyOnlineException();
            }
            var now = _time.GetUtcNow();
            var entry = new Entry(path, log.Bytes) { LastUsed = now, KeepUntil = now + ShortStay };
            _entries[key] = entry;
            TrimToLimit();
            return entry;
        }
        catch (Exception e)
        {
            log.Error = e.Message;
            TryDelete(path);
            throw;
        }
        finally
        {
            _downloads.TryRemove(key, out _);
            log.Milliseconds = (int)watch.ElapsedMilliseconds;
            _log.Log(log);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { } // Still open on Windows. The folder is emptied at the next start.
    }

    public sealed class Entry(string path, long size)
    {
        public string Path { get; } = path;
        public long Size { get; } = size;
        public DateTimeOffset LastUsed { get; set; }
        public DateTimeOffset KeepUntil { get; set; }
    }
}
