using System.Collections.Concurrent;
using Neox.Server.Data;
using Neox.Shared;

namespace Neox.Server.Storage;

/// <summary>
/// Fetches the chunks after the one a viewer is watching, so playback never waits for the storage.
/// It stays a fixed number of chunks ahead, and stops when the viewer pauses, jumps or logs out.
/// </summary>
public sealed class ReadAhead(ChunkStore store, ActivityGate gate, SettingsStore settings, ILogger<ReadAhead> logger)
{
    private readonly ConcurrentDictionary<(int User, string Track), Position> _positions = new();
    private readonly SemaphoreSlim _parallel = new(4);

    public void Watch(ChunkRequest request, IReadOnlyList<Segment> segments, int index)
    {
        var key = (request.UserId, $"{request.Folder}/{request.File[..request.File.IndexOf('/')]}");
        var position = _positions.GetOrAdd(key, _ => new Position());
        lock (position)
        {
            position.Index = index;
            if (position.Running)
                return;
            position.Running = true;
        }
        _ = RunAsync(key, position, request with { Reason = DownloadReason.Ahead }, segments);
    }

    private async Task RunAsync((int, string) key, Position position, ChunkRequest request, IReadOnlyList<Segment> segments)
    {
        try
        {
            while (Next() is { } file)
            {
                await _parallel.WaitAsync();
                try { await store.EnsureAsync(request with { File = file }, CancellationToken.None); }
                finally { _parallel.Release(); }
            }
        }
        catch (Exception e)
        {
            // The player asks for the chunk itself if it still needs it, and then sees the error.
            logger.LogDebug(e, "Reading ahead stopped");
            lock (position)
                position.Running = false;
        }

        string? Next()
        {
            lock (position)
            {
                var cache = settings.Get<CacheSettings>();
                var last = Math.Min(segments.Count - 1, position.Index + (request.Keep ? cache.QuickJumpChunksAhead : cache.ChunksAhead));
                if (gate.IsOnline(request.UserId))
                {
                    for (var i = position.Index + 1; i <= last; i++)
                    {
                        if (!store.Contains(request.Folder, segments[i].File))
                            return segments[i].File;
                    }
                }
                position.Running = false;
                _positions.TryRemove(KeyValuePair.Create(key, position));
                return null;
            }
        }
    }

    private sealed class Position
    {
        public int Index;
        public bool Running;
    }
}
