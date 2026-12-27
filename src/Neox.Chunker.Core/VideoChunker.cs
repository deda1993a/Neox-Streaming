using System.Globalization;
using System.Text;
using Neox.Shared;

namespace Neox.Chunker.Core;

public sealed record ChunkResult(string Folder, MediaManifest Manifest, IReadOnlyList<string> Warnings);

/// <summary>
/// Cuts a video file into chunks. Video, audio and subtitles are copied bit for bit, never compressed again.
/// The only thing that is encoded is the optional extra AAC copy.
/// </summary>
public sealed class VideoChunker(Ffmpeg ffmpeg)
{
    /// <summary>Added to every time in the chunks, so that none is below zero where sound starts before the picture.</summary>
    private const int TimeOffset = 1;

    private static readonly HashSet<string> BrowserVideo = ["h264", "hevc", "av1", "vp9"];

    // Video that the player decodes itself, with its software decoder.
    private static readonly HashSet<string> SoftwareVideo = ["mpeg1video", "mpeg2video", "vc1"];

    // Sound that every browser plays and every stream link carries. Anything else gets an AAC copy:
    // browsers need it for AC-3 and DTS, and TVs on a stream link for FLAC, Opus and the like.
    private static readonly HashSet<string> PlaysEverywhere = ["aac"];

    // Audio that fits in fMP4 chunks. Anything else is kept as one Matroska file.
    private static readonly HashSet<string> ChunkableAudio =
        ["aac", "opus", "flac", "ac3", "eac3", "dts", "truehd", "mp3", "mp2", "alac", "vorbis", "pcm_s16le", "pcm_s24le"];

    private static readonly HashSet<string> TextSubtitles =
        ["subrip", "ass", "ssa", "webvtt", "mov_text", "text"];

    // Containers that say when each picture is shown, also for VC-1.
    private static readonly HashSet<string> ContainersWithShowTimes = ["mpegts", "mpeg", "mov,mp4,m4a,3gp,3g2,mj2"];

    public async Task<ChunkResult> ChunkAsync(
        string source, string outputRoot, TitleInfo info, ChunkOptions options,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var probe = await ffmpeg.ProbeAsync(source, ct);
        var video = probe.Streams.FirstOrDefault(s => s is { Kind: "video", IsPicture: false })
            ?? throw new InvalidOperationException("The file has no video track.");
        if (probe.Duration <= 0)
            throw new InvalidOperationException("The length of the video could not be read.");

        var warnings = new List<string>();
        if (SoftwareVideo.Contains(video.Codec))
            warnings.Add($"The video is {video.Codec}. Browsers can't decode it, so the player uses its software decoder, which needs a fast device for HD.");
        else if (!BrowserVideo.Contains(video.Codec))
            warnings.Add($"The video is {video.Codec}, which neither browsers nor the player's software decoder can play.");

        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(outputRoot, FolderName(info, id));
        Directory.CreateDirectory(folder);
        try
        {
            // Some sources, such as DVD files, have pictures without a time. ffmpeg fills those in.
            var arguments = new List<string> { "-fflags", "+genpts", "-i", source };
            var software = SoftwareVideo.Contains(video.Codec);
            var decodeTimes = false;
            if (software)
            {
                decodeTimes = !await ffmpeg.HasShowTimesAsync(source, video.Index, ct)
                    || (video.Codec == "vc1" && !ContainersWithShowTimes.Contains(probe.Format));
                AddPictureOutput(arguments, folder, "v", video.Index, decodeTimes);
            }
            else
            {
                AddChunkOutput(arguments, folder, "v", video.Index, options, video.Codec == "hevc" ? ["-c", "copy", "-tag:v", "hvc1"] : ["-c", "copy"]);
            }

            var audio = PlanAudio(probe, options, arguments, folder);
            var subtitles = PlanSubtitles(probe, arguments, folder, warnings);
            PictureChunks? pictures = null;
            await ffmpeg.ConvertAsync(arguments, s => progress?.Report(Math.Clamp(s / probe.Duration, 0, 1) * 0.99), ct,
                software ? async (stream, stop) => pictures = await CutPicturesAsync(stream, folder, "v", video.Codec, options, stop) : null);
            if (pictures?.Dropped > 0)
                warnings.Add($"The first {pictures.Dropped} pictures come before a key frame and were left out.");

            var poster = await MakePosterAsync(source, folder, probe.Duration, ct);
            var videoTrack = new VideoTrack
            {
                Id = "v",
                Codec = CodecString.FromInitFile(Path.Combine(folder, "v", "init.mp4")),
                CodecName = video.Codec,
                InitFile = "v/init.mp4",
                Segments = pictures?.Segments ?? ReadSegments(folder, "v"),
                Width = video.Width,
                Height = video.Height,
                FrameRate = Math.Round(video.FrameRate, 3),
                PixelAspect = Math.Round(video.PixelAspect, 6),
                DecodeTimes = decodeTimes,
                FirstTime = pictures?.FirstTime ?? await FirstTimeAsync(folder, "v", ct),
            };
            var manifest = new MediaManifest
            {
                Id = id,
                Title = info.Title,
                Description = info.Description,
                Year = info.Year,
                Series = info.Series,
                Season = info.Season,
                Episode = info.Episode,
                Duration = Math.Round(videoTrack.Segments.Sum(s => s.Duration), 3),
                TimeOffset = TimeOffset,
                Poster = poster,
                SourceFile = Path.GetFileName(source),
                Video = videoTrack,
                Audio = await BuildAudioAsync(audio, folder, ct),
                Subtitles = subtitles,
            };
            await File.WriteAllTextAsync(Path.Combine(folder, MediaManifest.FileName), manifest.ToJson(), ct);
            progress?.Report(1);
            return new ChunkResult(folder, manifest, warnings);
        }
        catch
        {
            Directory.Delete(folder, true);
            throw;
        }
    }

    private static List<PlannedAudio> PlanAudio(SourceInfo probe, ChunkOptions options, List<string> arguments, string folder)
    {
        var planned = new List<PlannedAudio>();
        var streams = probe.Streams.Where(s => s.Kind == "audio").ToList();
        foreach (var (stream, number) in streams.Select((s, i) => (s, i)))
        {
            var id = $"a{number}";
            var label = stream.Title ?? $"{LanguageName(stream.Language) ?? $"Track {number + 1}"} {ChannelName(stream.Channels)}";
            var isDefault = stream.Default || (number == 0 && !streams.Any(s => s.Default));

            var chunkable = ChunkableAudio.Contains(stream.Codec);
            if (chunkable)
            {
                AddChunkOutput(arguments, folder, id, stream.Index, options, ["-c", "copy", "-strict", "-2"]);
                planned.Add(new PlannedAudio(id, label, stream, isDefault, null));
            }
            else
            {
                arguments.AddRange(["-map", $"0:{stream.Index}", "-c", "copy", Path.Combine(folder, $"{id}.original.mka")]);
            }

            if (!PlaysEverywhere.Contains(stream.Codec) && (options.AddCompatibleAudio || !chunkable))
            {
                var (layout, bitrate) = stream.Channels switch
                {
                    1 => ("mono", "96k"),
                    >= 6 => ("5.1", "384k"),
                    _ => ("stereo", "192k"),
                };
                AddChunkOutput(arguments, folder, id + "c", stream.Index, options,
                    ["-c:a", "aac", "-b:a", bitrate, "-ar", "48000", "-af", $"aformat=channel_layouts={layout}"]);
                planned.Add(new PlannedAudio(id + "c", label,
                    stream with { Codec = "aac", Channels = layout == "mono" ? 1 : layout == "5.1" ? 6 : 2 }, isDefault, id));
            }
        }
        return planned;
    }

    private static List<SubtitleTrack> PlanSubtitles(SourceInfo probe, List<string> arguments, string folder, List<string> warnings)
    {
        var tracks = new List<SubtitleTrack>();
        foreach (var (stream, number) in probe.Streams.Where(s => s.Kind == "subtitle").Select((s, i) => (s, i)))
        {
            var isText = TextSubtitles.Contains(stream.Codec);
            var (extension, codec) = stream.Codec switch
            {
                "ass" or "ssa" => ("ass", "copy"),
                "subrip" => ("srt", "copy"),
                "mov_text" or "text" => ("srt", "srt"),
                "webvtt" => ("vtt", "copy"),
                "hdmv_pgs_subtitle" => ("sup", "copy"),
                _ => ("mks", "copy"),
            };
            var original = $"s{number}.original.{extension}";
            arguments.AddRange(["-map", $"0:{stream.Index}", "-c:s", codec]);
            if (extension == "mks")
                arguments.AddRange(["-f", "matroska"]); // ffmpeg doesn't know this ending.
            arguments.Add(Path.Combine(folder, original));
            if (isText)
                arguments.AddRange(["-map", $"0:{stream.Index}", "-c:s", "webvtt", Path.Combine(folder, $"s{number}.vtt")]);

            var label = stream.Title ?? LanguageName(stream.Language) ?? $"Subtitle {number + 1}";
            if (!isText && SubtitleTrack.PictureKind(stream.Codec, original) is null)
                warnings.Add($"Subtitle \"{label}\" is made of pictures ({stream.Codec}). It is kept, but the player can't show it.");
            tracks.Add(new SubtitleTrack
            {
                Id = $"s{number}",
                Label = label,
                Language = stream.Language,
                CodecName = stream.Codec,
                Default = stream.Default,
                Forced = stream.Forced,
                OriginalFile = original,
                WebVttFile = isText ? $"s{number}.vtt" : null,
            });
        }
        return tracks;
    }

    private static void AddChunkOutput(List<string> arguments, string folder, string track, int stream, ChunkOptions options, string[] codec)
    {
        var dir = Directory.CreateDirectory(Path.Combine(folder, track)).FullName;
        arguments.AddRange(["-map", $"0:{stream}", "-map_metadata", "-1", "-map_chapters", "-1"]);
        arguments.AddRange(codec);
        arguments.AddRange([
            // Every track is written on its own, so all of them must keep the times of the source.
            // The options stop ffmpeg from moving each track to zero and noting the difference
            // in an edit list, which browsers read in different ways.
            "-output_ts_offset", TimeOffset.ToString(CultureInfo.InvariantCulture),
            "-f", "hls", "-hls_playlist_type", "vod", "-hls_segment_type", "fmp4",
            "-hls_segment_options", "movflags=+frag_discont:use_editlist=0:avoid_negative_ts=disabled",
            "-hls_time", options.ChunkSeconds.ToString(CultureInfo.InvariantCulture),
            "-hls_fmp4_init_filename", "init.mp4",
            "-hls_segment_filename", ForFfmpeg(Path.Combine(dir, "%05d.m4s")),
            ForFfmpeg(Path.Combine(dir, "index.m3u8"))]);
    }

    /// <summary>
    /// ffmpeg takes the folder of a playlist to be what stands before the last "/". Windows divides
    /// folders with "\", so ffmpeg would write the init.mp4 of every track into the current folder.
    /// Windows reads "/" just as well.
    /// </summary>
    private static string ForFfmpeg(string path) => path.Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>
    /// Video that the player decodes itself goes through a pipe to this app, which cuts it into chunks.
    /// ffmpeg can't be trusted to do that: for VC-1 in Matroska it loses track of the key frames.
    /// </summary>
    private static void AddPictureOutput(List<string> arguments, string folder, string track, int stream, bool decodeTimes)
    {
        Directory.CreateDirectory(Path.Combine(folder, track));
        arguments.AddRange(["-map", $"0:{stream}", "-map_metadata", "-1", "-map_chapters", "-1", "-c", "copy"]);
        if (decodeTimes) // The show times are missing or made up, so they are set to the decode times.
            arguments.AddRange(["-bsf:v", "setts=pts=DTS"]);
        arguments.AddRange([
            "-output_ts_offset", TimeOffset.ToString(CultureInfo.InvariantCulture),
            "-movflags", "+frag_discont+delay_moov+default_base_moof", "-use_editlist", "0", "-avoid_negative_ts", "disabled",
            "-frag_duration", "500000", "-f", "mp4", "pipe:1"]);
    }

    private static async Task<PictureChunks> CutPicturesAsync(
        Stream video, string folder, string track, string codec, ChunkOptions options, CancellationToken ct)
    {
        var reader = new FragmentReader(video);
        await reader.ReadHeaderAsync(ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, track, "init.mp4"), reader.Header, ct);
        var chunker = new PictureChunker(folder, track, codec, reader.TimeScale, reader.TrackId, options.ChunkSeconds);
        await foreach (var sample in reader.ReadSamplesAsync(ct))
            chunker.Add(sample);
        return chunker.Finish();
    }

    private static async Task<List<AudioTrack>> BuildAudioAsync(List<PlannedAudio> planned, string folder, CancellationToken ct)
    {
        var tracks = new List<AudioTrack>();
        foreach (var audio in planned)
            tracks.Add(audio.Build(folder) with { FirstTime = await FirstTimeAsync(folder, audio.Id, ct) });
        return tracks;
    }

    /// <summary>When the first chunk of a track starts, in seconds of the times in the chunks.</summary>
    private static async Task<double?> FirstTimeAsync(string folder, string track, CancellationToken ct)
    {
        var first = Path.Combine(folder, track, "00000.m4s");
        if (!File.Exists(first))
            return null;
        using var data = new MemoryStream();
        data.Write(await File.ReadAllBytesAsync(Path.Combine(folder, track, "init.mp4"), ct));
        data.Write(await File.ReadAllBytesAsync(first, ct));
        data.Position = 0;
        var reader = new FragmentReader(data);
        await reader.ReadHeaderAsync(ct);
        await foreach (var sample in reader.ReadSamplesAsync(ct))
            return Math.Round((double)sample.ShowTime / reader.TimeScale, 6);
        return null;
    }

    private static List<Segment> ReadSegments(string folder, string track)
    {
        var playlist = Path.Combine(folder, track, "index.m3u8");
        var segments = new List<Segment>();
        double duration = 0;
        foreach (var line in File.ReadLines(playlist))
        {
            if (line.StartsWith("#EXTINF:"))
                duration = double.Parse(line[8..].TrimEnd(','), CultureInfo.InvariantCulture);
            else if (line.Length > 0 && line[0] != '#')
                segments.Add(new Segment($"{track}/{line}", duration, new FileInfo(Path.Combine(folder, track, line)).Length));
        }
        File.Delete(playlist); // The server builds playlists from the manifest.
        return segments;
    }

    private async Task<string?> MakePosterAsync(string source, string folder, double duration, CancellationToken ct)
    {
        const string name = "poster.jpg";
        try
        {
            await ffmpeg.ConvertAsync([
                "-ss", (duration * 0.15).ToString("F2", CultureInfo.InvariantCulture), "-i", source, "-map", "0:V:0",
                "-frames:v", "1", "-vf", "scale=iw*sar:ih,scale=640:-2,setsar=1", "-q:v", "4", Path.Combine(folder, name)], null, ct);
        }
        catch (InvalidOperationException) { }
        return File.Exists(Path.Combine(folder, name)) ? name : null;
    }

    private static string FolderName(TitleInfo info, string id)
    {
        var text = info.Series is null ? info.Title : $"{info.Series} S{info.Season ?? 1:D2}E{info.Episode ?? 0:D2}";
        var slug = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
                slug.Append(c);
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }
        var name = slug.ToString().Trim('-');
        return $"{(name.Length > 60 ? name[..60] : name)}-{id[..8]}".TrimStart('-');
    }

    private static string ChannelName(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        6 => "5.1",
        8 => "7.1",
        _ => $"{channels} channels",
    };

    private static string? LanguageName(string? code)
    {
        if (code is null)
            return null;
        // Matroska uses the bibliographic ISO 639-2 codes, which .NET doesn't know.
        var lookup = code switch
        {
            "ger" => "deu", "fre" => "fra", "cze" => "ces", "slo" => "slk", "rum" => "ron", "dut" => "nld",
            "gre" => "ell", "chi" => "zho", "per" => "fas", "ice" => "isl", "alb" => "sqi", "mac" => "mkd",
            _ => code,
        };
        var culture = CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(c =>
            c.ThreeLetterISOLanguageName == lookup || c.TwoLetterISOLanguageName == lookup);
        return culture?.EnglishName ?? code;
    }

    private sealed record PlannedAudio(string Id, string Label, SourceStream Stream, bool Default, string? CopyOf)
    {
        public AudioTrack Build(string folder) => new()
        {
            Id = Id,
            Label = Label,
            Language = Stream.Language,
            Channels = Stream.Channels,
            Default = Default,
            CompatibleCopyOf = CopyOf,
            Codec = CodecString.FromInitFile(Path.Combine(folder, Id, "init.mp4")),
            CodecName = Stream.Codec,
            InitFile = $"{Id}/init.mp4",
            Segments = ReadSegments(folder, Id),
        };
    }
}
