using System.Globalization;
using Neox.Shared;

namespace Neox.Chunker.Core;

/// <summary>What <see cref="PictureChunker"/> wrote.</summary>
/// <param name="FirstTime">Seconds, in the times of the chunks, at which the first picture is shown.</param>
/// <param name="Dropped">Pictures before the first key frame, which nothing could decode.</param>
public sealed record PictureChunks(IReadOnlyList<Segment> Segments, double FirstTime, int Dropped);

/// <summary>
/// Cuts the pictures of a video track into chunk files that each start with a key frame.
/// It is used for the video that the player decodes itself, where ffmpeg's own cutting can't be relied on.
/// </summary>
public sealed class PictureChunker(string folder, string track, string codec, uint timeScale, uint trackId, double chunkSeconds)
{
    private const double LongestChunkSeconds = 120;
    private const long LargestChunkBytes = 1L << 30;

    private readonly List<CodedSample> _current = [];
    private readonly List<(string File, long Size, long ShowTime)> _written = [];
    private long _currentBytes;
    private long _end = long.MinValue;
    private int _dropped;

    public void Add(CodedSample sample)
    {
        var key = CodedPicture.IsKey(codec, sample.Data) ?? sample.Sync;
        if (_current.Count == 0 && _written.Count == 0 && !key)
        {
            _dropped++; // Nothing can be decoded before the first key frame.
            return;
        }
        if (_current.Count > 0)
        {
            var seconds = (sample.DecodeTime - _current[0].DecodeTime) / (double)timeScale;
            if (key && seconds >= chunkSeconds)
                Flush();
            else if (seconds > LongestChunkSeconds || _currentBytes > LargestChunkBytes)
                throw new InvalidOperationException("The video has too few key frames to be cut into chunks.");
        }
        _current.Add(sample with { Sync = key });
        _currentBytes += sample.Data.Length;
        _end = Math.Max(_end, sample.ShowTime + sample.Duration);
    }

    public PictureChunks Finish()
    {
        if (_current.Count > 0)
            Flush();
        if (_written.Count == 0)
            throw new InvalidOperationException("The video has no key frame, so it can't be cut into chunks.");
        var segments = _written.Select((chunk, i) =>
        {
            var next = i + 1 < _written.Count ? _written[i + 1].ShowTime : _end;
            return new Segment($"{track}/{chunk.File}", Math.Round(Math.Max(next - chunk.ShowTime, 1) / (double)timeScale, 6), chunk.Size);
        }).ToList();
        return new PictureChunks(segments, Math.Round(_written[0].ShowTime / (double)timeScale, 6), _dropped);
    }

    private void Flush()
    {
        var name = _written.Count.ToString("D5", CultureInfo.InvariantCulture) + ".m4s";
        using (var file = File.Create(Path.Combine(folder, track, name)))
            FragmentWriter.Write(file, (uint)_written.Count + 1, trackId, _current);
        _written.Add((name, new FileInfo(Path.Combine(folder, track, name)).Length, _current[0].ShowTime));
        _current.Clear();
        _currentBytes = 0;
    }
}
