using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neox.Shared;

/// <summary>
/// Describes one chunked title. The chunker writes it as manifest.json next to the chunks,
/// and the server builds the HLS playlists from it.
/// </summary>
public sealed record MediaManifest
{
    public const string FileName = "manifest.json";
    public const int CurrentVersion = 1;

    public int FormatVersion { get; init; } = CurrentVersion;
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public int? Year { get; init; }

    /// <summary>Series name. Null for a movie.</summary>
    public string? Series { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }

    /// <summary>Full running time of the title in seconds, not of a chunk.</summary>
    public required double Duration { get; init; }

    /// <summary>Seconds that the times in the chunks are ahead of the times in the source file.</summary>
    public double TimeOffset { get; init; }
    public string? Poster { get; init; }
    public string? SourceFile { get; init; }
    public required VideoTrack Video { get; init; }
    public IReadOnlyList<AudioTrack> Audio { get; init; } = [];
    public IReadOnlyList<SubtitleTrack> Subtitles { get; init; } = [];

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static MediaManifest Parse(string json)
    {
        var manifest = JsonSerializer.Deserialize<MediaManifest>(json, Json)
            ?? throw new InvalidDataException("The manifest is empty.");
        if (manifest.FormatVersion > CurrentVersion)
            throw new InvalidDataException($"The manifest has version {manifest.FormatVersion}, and this server reads up to {CurrentVersion}.");
        if (!(manifest.Duration > 0) || manifest.Video.Segments.Count == 0)
            throw new InvalidDataException("The manifest has no video chunks.");
        return manifest;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public record Segment(string File, double Duration, long Size);

public abstract record ChunkedTrack
{
    public required string Id { get; init; }

    /// <summary>RFC 6381 codec string, which browsers use to say whether they can play the track.</summary>
    public required string Codec { get; init; }
    public required string CodecName { get; init; }
    public required string InitFile { get; init; }
    public required IReadOnlyList<Segment> Segments { get; init; }

    /// <summary>Seconds, in the times of the chunks, at which the first chunk starts. Manifests of the first chunker version only have it for software decoded video.</summary>
    public double? FirstTime { get; init; }
}

public sealed record VideoTrack : ChunkedTrack
{
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }

    /// <summary>Width of a pixel divided by its height. DVDs have pixels that aren't square.</summary>
    public double PixelAspect { get; init; } = 1;

    /// <summary>
    /// True when the source only said when each picture is decoded, as Matroska does for VC-1.
    /// The player then shows a picture at the moment the decoder releases it. Only used for software decoded video.
    /// </summary>
    public bool DecodeTimes { get; init; }
}

public sealed record AudioTrack : ChunkedTrack
{
    public required string Label { get; init; }
    public string? Language { get; init; }
    public int Channels { get; init; }
    public bool Default { get; init; }

    /// <summary>Set on an extra AAC copy: the id of the untouched original it stands in for.</summary>
    public string? CompatibleCopyOf { get; init; }
}

public sealed record SubtitleTrack
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public string? Language { get; init; }
    public required string CodecName { get; init; }
    public bool Default { get; init; }
    public bool Forced { get; init; }

    /// <summary>The subtitle as it was in the source file.</summary>
    public required string OriginalFile { get; init; }

    /// <summary>WebVTT version for the browser. Null for picture subtitles, which have no text.</summary>
    public string? WebVttFile { get; init; }

    /// <summary>
    /// How the player shows the track: "text", or for the picture subtitles that it can draw,
    /// "pgs" (Blu-ray) or "vobsub" (DVD). Null when the track is kept but can't be shown.
    /// </summary>
    [JsonIgnore]
    public string? PlayerKind => WebVttFile is not null ? "text" : PictureKind(CodecName, OriginalFile);

    /// <summary>The file that the player reads: the WebVTT version, or for picture subtitles the original.</summary>
    [JsonIgnore]
    public string? PlayerFile => PlayerKind is null ? null : WebVttFile ?? OriginalFile;

    /// <summary>Which kind of picture subtitle the player can draw from a file with this codec, or null.</summary>
    public static string? PictureKind(string codecName, string file) => codecName switch
    {
        "hdmv_pgs_subtitle" when file.EndsWith(".sup", StringComparison.Ordinal) => "pgs",
        "dvd_subtitle" when file.EndsWith(".mks", StringComparison.Ordinal) => "vobsub",
        _ => null,
    };
}
