using Neox.Shared;

namespace Neox.Server.Streaming;

/// <summary>Which sound a stream link carries where a title has the original and an AAC copy of it.</summary>
public enum StreamSound
{
    /// <summary>The original sound, except DTS, which many TVs can't decode: there the AAC copy.</summary>
    Compatible,

    /// <summary>Always the original sound.</summary>
    Original,

    /// <summary>The AAC copy wherever there is one.</summary>
    Aac,
}

/// <summary>What goes into the piece for one video chunk.</summary>
/// <param name="Start">Seconds, in the times of the chunks, at which the chunk starts.</param>
/// <param name="From">Sound from this moment on goes into the piece. Unlimited at the first chunk.</param>
/// <param name="To">Sound from this moment on goes into the next piece. Unlimited at the last chunk.</param>
/// <param name="NextStart">When the next chunk starts. Null at the last chunk.</param>
/// <param name="Sound">For each sound track, the numbers of the chunks that hold sound for the piece.</param>
public sealed record PiecePlan(double Start, double From, double To, double? NextStart, IReadOnlyList<(AudioTrack Track, IReadOnlyList<int> Chunks)> Sound);

/// <summary>Works out from the manifest what a piece is made of.</summary>
public static class PiecePlanner
{
    // The codings that a transport stream carries and TVs know from broadcasts and discs.
    private static readonly HashSet<string> Carried = ["aac", "ac3", "eac3", "dts", "mp2", "mp3"];
    private const int MostSoundTracks = 6;

    /// <summary>When each chunk of a track starts, in the times of the chunks, with the end of the last one added.</summary>
    public static double[] Starts(ChunkedTrack track, double timeOffset)
    {
        var starts = new double[track.Segments.Count + 1];
        starts[0] = track.FirstTime ?? timeOffset;
        for (var i = 0; i < track.Segments.Count; i++)
            starts[i + 1] = starts[i] + track.Segments[i].Duration;
        return starts;
    }

    /// <summary>The sound tracks for a stream link: one for each original track, the default one first.</summary>
    public static List<AudioTrack> ChooseSound(MediaManifest manifest, StreamSound mode)
    {
        var chosen = new List<AudioTrack>();
        foreach (var track in manifest.Audio)
        {
            if (track.CompatibleCopyOf is { } original)
            {
                // A copy whose original isn't cut into chunks stands on its own.
                if (manifest.Audio.All(a => a.Id != original))
                    chosen.Add(track);
                continue;
            }
            var copy = manifest.Audio.FirstOrDefault(a => a.CompatibleCopyOf == track.Id);
            var useCopy = copy is not null && (mode == StreamSound.Aac
                || !Carried.Contains(track.CodecName)
                || (mode == StreamSound.Compatible && track.CodecName == "dts"));
            var pick = useCopy ? copy! : track;
            if (Carried.Contains(pick.CodecName))
                chosen.Add(pick);
        }
        return chosen.OrderByDescending(a => a.Default).Take(MostSoundTracks).ToList();
    }

    public static PiecePlan Plan(MediaManifest manifest, int index, IReadOnlyList<AudioTrack> sound)
    {
        var starts = Starts(manifest.Video, manifest.TimeOffset);
        var last = index == manifest.Video.Segments.Count - 1;
        var from = index == 0 ? double.NegativeInfinity : starts[index];
        var to = last ? double.PositiveInfinity : starts[index + 1];
        var chunks = new List<(AudioTrack, IReadOnlyList<int>)>();
        foreach (var track in sound)
        {
            // Without an exact start in the manifest the chunks next to the estimate are read as well.
            var margin = track.FirstTime is null ? 1.5 : 0.1;
            var times = Starts(track, manifest.TimeOffset);
            var numbers = new List<int>();
            for (var i = 0; i < track.Segments.Count; i++)
            {
                var end = i == track.Segments.Count - 1 ? double.PositiveInfinity : times[i + 1];
                var start = i == 0 ? double.NegativeInfinity : times[i];
                if (end > from - margin && start < to + margin)
                    numbers.Add(i);
            }
            chunks.Add((track, numbers));
        }
        return new PiecePlan(starts[index], from, to, last ? null : starts[index + 1], chunks);
    }
}
