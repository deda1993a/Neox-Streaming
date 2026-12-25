using System.IO.Pipelines;

namespace Neox.Server.Streaming;

/// <summary>
/// What stream links send while nothing is on: a still picture that says so, with silence.
/// A player outside the browser stops when its stream runs dry, so the channel never does.
/// </summary>
/// <remarks>
/// The clip is part of the server, made by tools/filler/make.sh. It is 6.4 seconds long, which is exactly
/// 160 pictures and 300 sound frames, so one round follows the other without a seam in the times.
/// Nothing is downloaded for it.
/// </remarks>
public sealed class Filler
{
    /// <summary>The number that stands for the clip where a piece names its title.</summary>
    public const int MediaId = 0;

    public const double Seconds = 6.4;

    /// <summary>
    /// In a playlist the times of the rounds run on from each other. After this many rounds, two hours,
    /// they start again, which keeps them far below the largest time a transport stream can hold.
    /// </summary>
    public const int Rounds = 1125;

    private const long Ticks = 576000;

    private readonly TsVideo _video;
    private readonly TsAudio[] _audio;
    private readonly double _start;

    public Filler()
    {
        var videoSetup = TrackSetup.Parse(Read("video-init.mp4"));
        var soundSetup = TrackSetup.Parse(Read("sound-init.mp4"));
        var video = Read("video.m4s");
        _video = new TsVideo(
            ElementaryStream.Create("h264", videoSetup) ?? throw new InvalidDataException("The clip for when nothing is on has no H.264 video."),
            videoSetup, video, DecodeTimes: false);
        _audio =
        [
            new TsAudio(
                ElementaryStream.Create("aac", soundSetup) ?? throw new InvalidDataException("The clip for when nothing is on has no AAC sound."),
                soundSetup, [Read("sound.m4s")], null),
        ];
        _start = videoSetup.ReadSamples(video)[0].ShowTime / (double)videoSetup.TimeScale;
    }

    /// <summary>Writes one round of the clip and returns its size in bytes.</summary>
    /// <param name="index">Which round it is since the clip came on.</param>
    /// <param name="keepMs">Set when a programme starts inside this round: only so many milliseconds are sent.</param>
    /// <param name="startsAt">For one long stream: the seconds since the stream began at which this round starts. Null for a piece of a playlist.</param>
    public Task<long> WriteAsync(PipeWriter output, int index, int? keepMs, double? startsAt, int mapVersion, bool jump, CancellationToken ct)
    {
        var options = new TsPieceOptions
        {
            // Exactly the sound that belongs to the pictures, so that the rounds join up.
            From = _start,
            To = _start + Seconds,
            End = keepMs is { } keep ? _start + keep / 1000.0 : null,
            MapVersion = mapVersion,
            Jump = jump,
        };
        var shift = startsAt is { } at ? TsPiece.Ticks(at - _start) : index % Rounds * Ticks;
        return TsPiece.WriteAsync(output, _video, _audio, options with { Shift = options.Shift + shift }, ct);
    }

    private static byte[] Read(string name)
    {
        using var stream = typeof(Filler).Assembly.GetManifestResourceStream($"Filler.{name}")
            ?? throw new InvalidOperationException($"The server was built without {name}.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
