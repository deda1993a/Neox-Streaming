using System.Collections.Concurrent;
using System.IO.Pipelines;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Shared;

namespace Neox.Server.Streaming;

/// <summary>
/// Makes the pieces that stream links send. The chunks come through the chunk store like for any other viewer,
/// so they are only downloaded while somebody is there, and every download is logged under the user of the link.
/// </summary>
public sealed class StreamPieces(ChunkStore store, ReadAhead ahead)
{
    private readonly ConcurrentDictionary<(string Title, string Track), Task<(TrackSetup Setup, ElementaryStream? Stream)>> _tracks = new();

    /// <summary>Writes one piece and returns its size in bytes.</summary>
    /// <param name="startsAt">For one long stream: the seconds since the stream began at which this piece starts. Null for a piece of a playlist.</param>
    /// <param name="jump">The piece doesn't follow on from the one sent before it in the same stream.</param>
    public async Task<long> WriteAsync(
        PipeWriter output, MediaEntry media, int index, int? keepMs, User user,
        double? startsAt, int mapVersion, bool jump, CancellationToken ct)
    {
        var manifest = media.Manifest;
        var plan = PiecePlanner.Plan(manifest, index, PiecePlanner.ChooseSound(manifest, user.StreamSound));
        var videoTrack = await TrackAsync(media, manifest.Video, user, ct);
        if (videoTrack.Stream is null)
            throw new NotSupportedException($"A stream link can't carry {manifest.Video.CodecName} video.");

        // Everything the piece needs is fetched side by side.
        var videoChunk = LoadAsync(media, manifest.Video, index, user, ct);
        var soundLoads = plan.Sound.Select(async sound =>
        {
            var track = await TrackAsync(media, sound.Track, user, ct);
            if (track.Stream is null)
                return null;
            var chunks = await Task.WhenAll(sound.Chunks.Select(chunk => LoadAsync(media, sound.Track, chunk, user, ct)));
            return new TsAudio(track.Stream, track.Setup, chunks, sound.Track.Language);
        }).ToList();
        var video = new TsVideo(videoTrack.Stream, videoTrack.Setup, await videoChunk, manifest.Video.DecodeTimes);
        var audio = (await Task.WhenAll(soundLoads)).OfType<TsAudio>().ToList();

        var options = new TsPieceOptions
        {
            From = plan.From,
            To = plan.To,
            NextStart = plan.NextStart,
            End = keepMs is { } keep ? plan.Start + keep / 1000.0 : null,
            MapVersion = mapVersion,
            Jump = jump,
        };
        if (startsAt is { } at)
            options = options with { Shift = options.Shift + TsPiece.Ticks(at - plan.Start) };
        return await TsPiece.WriteAsync(output, video, audio, options, ct);
    }

    private ChunkRequest Request(MediaEntry media, string file, User user) =>
        new(user.Id, user.Name, media.Id, media.Title, media.Folder, file, false, DownloadReason.Playing, ViaStreamLink: true);

    private async Task<ReadOnlyMemory<byte>> LoadAsync(MediaEntry media, ChunkedTrack track, int index, User user, CancellationToken ct)
    {
        var request = Request(media, track.Segments[index].File, user);
        ahead.Watch(request, track.Segments, index);
        return await ReadAsync(request, ct);
    }

    private async Task<byte[]> ReadAsync(ChunkRequest request, CancellationToken ct)
    {
        await using var file = await store.OpenAsync(request, ct);
        var data = new byte[file.Length];
        await file.ReadExactlyAsync(data, ct);
        return data;
    }

    /// <summary>What a track's init file says. It is read once per title and track.</summary>
    private async Task<(TrackSetup Setup, ElementaryStream? Stream)> TrackAsync(MediaEntry media, ChunkedTrack track, User user, CancellationToken ct)
    {
        var key = (media.Manifest.Id, track.Id);
        var load = _tracks.GetOrAdd(key, _ => LoadTrackAsync(media, track, user));
        try
        {
            return await load.WaitAsync(ct);
        }
        catch when (load.IsFaulted || load.IsCanceled)
        {
            _tracks.TryRemove(KeyValuePair.Create(key, load));
            throw;
        }
    }

    private async Task<(TrackSetup, ElementaryStream?)> LoadTrackAsync(MediaEntry media, ChunkedTrack track, User user)
    {
        var setup = TrackSetup.Parse(await ReadAsync(Request(media, track.InitFile, user), CancellationToken.None));
        return (setup, ElementaryStream.Create(track.CodecName, setup));
    }
}

/// <summary>Notes which stream links are playing, for the server's log and the admin pages.</summary>
public sealed class StreamUse(TimeProvider time, ILogger<StreamUse> logger)
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<int, DateTimeOffset> _seen = new();

    public void Note(User user, string? address)
    {
        var now = time.GetUtcNow();
        var before = _seen.TryGetValue(user.Id, out var seen) ? seen : (DateTimeOffset?)null;
        _seen[user.Id] = now;
        if (before is null || now - before > Quiet)
            logger.LogInformation("The stream link of {User} is playing, from {Address}", user.Name, address);
    }

    public bool IsPlaying(int userId) => _seen.TryGetValue(userId, out var seen) && time.GetUtcNow() - seen <= Quiet;

    public int PlayingCount => _seen.Keys.Count(IsPlaying);
}
