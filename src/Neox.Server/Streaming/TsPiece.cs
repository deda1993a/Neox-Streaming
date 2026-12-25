using System.Buffers;
using System.IO.Pipelines;

namespace Neox.Server.Streaming;

/// <summary>The video chunk that a piece is made from.</summary>
/// <param name="DecodeTimes">The chunk only says when each picture is decoded. The show times are then worked out here.</param>
public sealed record TsVideo(ElementaryStream Stream, TrackSetup Setup, ReadOnlyMemory<byte> Chunk, bool DecodeTimes);

/// <summary>One sound track of a piece, with the chunks that hold the sound for it.</summary>
public sealed record TsAudio(ElementaryStream Stream, TrackSetup Setup, IReadOnlyList<ReadOnlyMemory<byte>> Chunks, string? Language);

public sealed record TsPieceOptions
{
    /// <summary>Seconds, in the times of the chunks. Sound from this moment on goes into the piece.</summary>
    public double From { get; init; } = double.NegativeInfinity;

    /// <summary>Sound from this moment on belongs to the next piece.</summary>
    public double To { get; init; } = double.PositiveInfinity;

    /// <summary>When the programme is cut off inside the piece: nothing that is shown or heard from this moment on is sent.</summary>
    public double? End { get; init; }

    /// <summary>When the first picture of the next chunk is decoded. Null for the last chunk. Only used with decode times.</summary>
    public double? NextStart { get; init; }

    /// <summary>Added to every time, in 90,000ths of a second.</summary>
    public long Shift { get; init; } = 10 * TsPiece.Second;

    public int MapVersion { get; init; }

    /// <summary>The times don't follow on from the piece that was sent before, as at a change of programme in one long stream.</summary>
    public bool Jump { get; init; }
}

/// <summary>
/// Repackages one video chunk, and the sound that goes with it, as a piece of MPEG transport stream.
/// Nothing is decoded or encoded: the pictures and the sound are the ones from the chunks.
/// </summary>
public static class TsPiece
{
    public const long Second = 90000;

    /// <summary>The kinds of video that a transport stream carries.</summary>
    public static bool Carries(string videoCodec) => videoCodec is "h264" or "hevc" or "mpeg1video" or "mpeg2video" or "vc1";

    // The clock runs this far behind the pictures, which gives a player time to receive them.
    private const long ClockLead = 63000;
    private const int SoundBytesPerPacket = 2930;
    private const long LongestSoundPacket = Second / 2;
    private const int FlushBytes = 128 * 1024;

    private readonly record struct Unit(long Time, int Track, int First, int Count);

    /// <summary>Returns the number of bytes written.</summary>
    public static async Task<long> WriteAsync(PipeWriter output, TsVideo video, IReadOnlyList<TsAudio> audio, TsPieceOptions options, CancellationToken ct)
    {
        var pictures = video.Setup.ReadSamples(video.Chunk);
        if (pictures.Count == 0)
            throw new InvalidDataException("The chunk has no pictures.");
        var decode = pictures.Select(p => Scale(p.DecodeTime, video.Setup.TimeScale)).ToArray();
        var show = video.DecodeTimes
            ? ShowTimes(video.Stream, pictures, decode, options.NextStart is { } next ? Ticks(next) : null, video.Setup.TimeScale)
            : pictures.Select(p => Scale(p.ShowTime, video.Setup.TimeScale)).ToArray();

        var end = options.End is { } cut ? Ticks(cut) : long.MaxValue;
        var pictureCount = pictures.Count;
        if (end != long.MaxValue)
        {
            // Pictures are stored in the order they are decoded, so everything up to the last one that is still shown stays.
            pictureCount = 1;
            for (var i = 1; i < pictures.Count; i++)
            {
                if (show[i] < end)
                    pictureCount = i + 1;
            }
        }

        var units = new List<Unit>(pictureCount + 64);
        for (var i = 0; i < pictureCount; i++)
            units.Add(new Unit(decode[i], -1, i, 1));

        var from = double.IsNegativeInfinity(options.From) ? long.MinValue : Ticks(options.From);
        var to = Math.Min(double.IsPositiveInfinity(options.To) ? long.MaxValue : Ticks(options.To), end);
        var frames = new List<Sample>[audio.Count];
        var lastUnit = new int[audio.Count];
        for (var track = 0; track < audio.Count; track++)
        {
            var scale = audio[track].Setup.TimeScale;
            var list = frames[track] = [];
            foreach (var chunk in audio[track].Chunks)
            {
                foreach (var frame in audio[track].Setup.ReadSamples(chunk))
                {
                    var time = Scale(frame.ShowTime, scale);
                    if (time >= from && time < to)
                        list.Add(frame);
                }
            }
            // A few frames share one packet, which keeps the overhead for small frames low.
            var times = EvenTimes(list.Select(f => f.ShowTime).ToArray(), scale);
            lastUnit[track] = -1;
            for (var first = 0; first < list.Count;)
            {
                var start = times[first];
                var (count, bytes) = (0, 0);
                while (first + count < list.Count
                       && (count == 0 || (bytes + list[first + count].Data.Length + 7 <= SoundBytesPerPacket
                                          && times[first + count] - start < LongestSoundPacket)))
                {
                    bytes += list[first + count].Data.Length + 7;
                    count++;
                }
                lastUnit[track] = units.Count;
                units.Add(new Unit(start, track, first, count));
                first += count;
            }
        }
        // Sound goes out before the picture that is decoded at the same moment.
        var order = Enumerable.Range(0, units.Count).OrderBy(i => units[i].Time).ThenBy(i => units[i].Track < 0 ? 1 : 0).ThenBy(i => i).ToList();

        var videoTrack = new TsTrack(video.Stream, 0x100 + video.Stream.Kind, null);
        var audioTracks = audio.Select((a, i) => new TsTrack(a.Stream, 0x200 + 0x10 * i + a.Stream.Kind, a.Language)).ToList();
        var writer = new TsWriter(output, [videoTrack, .. audioTracks], options.MapVersion);
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        var tablesEvery = Math.Max(1, pictureCount / 15);
        long flushed = 0;

        writer.WriteTables();
        foreach (var index in order)
        {
            var unit = units[index];
            buffer.ResetWrittenCount();
            if (unit.Track < 0)
            {
                var picture = pictures[unit.First];
                video.Stream.Write(buffer, picture);
                writer.WritePes(videoTrack, buffer.WrittenSpan, show[unit.First] + options.Shift, decode[unit.First] + options.Shift,
                    picture.Sync, decode[unit.First] + options.Shift - ClockLead, unit.First == pictureCount - 1, options.Jump && unit.First == 0);
                if ((unit.First + 1) % tablesEvery == 0)
                    writer.WriteTables();
            }
            else
            {
                for (var i = 0; i < unit.Count; i++)
                    audio[unit.Track].Stream.Write(buffer, frames[unit.Track][unit.First + i]);
                writer.WritePes(audioTracks[unit.Track], buffer.WrittenSpan, unit.Time + options.Shift, null, false, null,
                    index == lastUnit[unit.Track], options.Jump && unit.First == 0);
            }
            if (writer.BytesWritten - flushed >= FlushBytes)
            {
                flushed = writer.BytesWritten;
                if ((await output.FlushAsync(ct)).IsCanceled)
                    throw new OperationCanceledException(ct);
            }
        }
        writer.Finish();
        await output.FlushAsync(ct);
        return writer.BytesWritten;
    }

    public static long Ticks(double seconds) => (long)Math.Round(seconds * Second);

    private static long Scale(long time, uint timeScale) => (long)Math.Round(time * (double)Second / timeScale);

    /// <summary>
    /// The times of the sound frames of one piece, evened out and in 90,000ths of a second.
    /// </summary>
    /// <remarks>
    /// Chunks keep the times of their source, and sources stamp sound loosely: Matroska rounds to milliseconds,
    /// and DVD files now and then stamp a frame a whole frame late. Sound frames follow each other without gaps,
    /// so a player should get the straight line through those times. Where the times don't fit a line,
    /// the sound of the source really has a gap, and they stay as they are.
    /// </remarks>
    /// <param name="times">When each frame starts, in units of <paramref name="timeScale"/> a second.</param>
    public static long[] EvenTimes(IReadOnlyList<long> times, uint timeScale)
    {
        var count = times.Count;
        var result = new long[count];
        for (var i = 0; i < count; i++)
            result[i] = Scale(times[i], timeScale);
        if (count < 8)
            return result;

        // A first guess that a few frames with a wrong time don't move: the length of a frame is the middle value
        // of the rises between frames half the piece apart, and the line then goes through the middle of the frames.
        var first = times[0];
        var half = count / 2;
        var rises = new double[count - half];
        for (var i = 0; i < rises.Length; i++)
            rises[i] = (times[i + half] - times[i]) / (double)half;
        Array.Sort(rises);
        var step = rises[rises.Length / 2];
        if (step <= 0)
            return result;
        var origins = new double[count];
        for (var i = 0; i < count; i++)
            origins[i] = times[i] - first - step * i;
        Array.Sort(origins);
        var origin = origins[count / 2];

        // Then the best line through the frames that fit the guess, which also evens out rounded times.
        double fitted = 0, sumIndex = 0, sumTime = 0, sumIndexIndex = 0, sumIndexTime = 0;
        for (var i = 0; i < count; i++)
        {
            double time = times[i] - first;
            if (Math.Abs(time - (origin + step * i)) > step / 2)
                continue;
            fitted++;
            sumIndex += i;
            sumTime += time;
            sumIndexIndex += (double)i * i;
            sumIndexTime += i * time;
        }
        var spread = fitted * sumIndexIndex - sumIndex * sumIndex;
        if (fitted >= half && spread > 0)
        {
            step = (fitted * sumIndexTime - sumIndex * sumTime) / spread;
            origin = (sumTime - step * sumIndex) / fitted;
        }

        var even = new long[count];
        for (var i = 0; i < count; i++)
        {
            var time = origin + step * i;
            if (Math.Abs(times[i] - first - time) > step * 1.5)
                return result;
            even[i] = (long)Math.Round((first + time) * Second / timeScale);
        }
        return even;
    }

    /// <summary>
    /// Works out when each picture is shown from when it is decoded, the way MPEG-2 and VC-1 decoders do it:
    /// a picture that others need is shown when the next such picture is decoded, every other picture at once.
    /// </summary>
    private static long[] ShowTimes(ElementaryStream stream, List<Sample> pictures, long[] decode, long? nextStart, uint timeScale)
    {
        var show = new long[pictures.Count];
        var waiting = -1;
        for (var i = 0; i < pictures.Count; i++)
        {
            if (!stream.IsReference(pictures[i].Data.Span))
            {
                show[i] = decode[i];
                continue;
            }
            if (waiting >= 0)
                show[waiting] = decode[i];
            waiting = i;
        }
        if (waiting >= 0)
            show[waiting] = nextStart ?? decode[^1] + Scale(pictures[^1].Duration, timeScale);
        return show;
    }
}
