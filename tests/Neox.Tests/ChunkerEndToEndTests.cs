using System.IO.Pipelines;
using Neox.Chunker.Core;
using Neox.Server.Streaming;
using Neox.Shared;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>Three short videos made with ffmpeg, and what the chunker makes of them. Built once for all tests of the class.</summary>
public sealed class ChunkedTitles : IAsyncLifetime
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"neox-test-{Guid.NewGuid():N}");

    /// <summary>15 seconds of H.264 with pictures out of order, AC-3 and AAC sound and a text subtitle, in Matroska.</summary>
    public string FilmSource => Path.Combine(Folder, "My Film (2019).mkv");
    public ChunkResult Film { get; private set; } = null!;

    /// <summary>12 seconds as on a DVD: MPEG-2 video with pixels that aren't square, and MP2 sound.</summary>
    public string DvdSource => Path.Combine(Folder, "Disc Show S02E03.vob");
    public ChunkResult Dvd { get; private set; } = null!;

    /// <summary>6 seconds as ripped from a disc into Matroska: with the picture subtitles of a DVD and those of a Blu-ray.</summary>
    public string DiscSource => Path.Combine(Folder, "Disc Film (2004).mkv");
    public ChunkResult Disc { get; private set; } = null!;

    /// <summary>The Blu-ray subtitles that went into <see cref="DiscSource"/>: boxes from second 1 to 2 and from 3 to 4.5.</summary>
    public byte[] PictureSubtitles { get; } = PgsFile.Make(720, 576, (1, 2, 160, 480, 400, 60), (3, 4.5, 100, 40, 301, 41));

    public async Task InitializeAsync()
    {
        if (Ffmpeg.Find() is not { } ffmpeg)
            return;
        Directory.CreateDirectory(Folder);
        var subtitles = Path.Combine(Folder, "subs.srt");
        await File.WriteAllTextAsync(subtitles, "1\n00:00:01,000 --> 00:00:03,000\nHello there.\n\n2\n00:00:09,500 --> 00:00:12,250\nÁrvíztűrő tükörfúrógép\n");

        await Tools.FfmpegAsync(
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=15",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=15",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=44100:duration=15",
            "-i", subtitles,
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s",
            "-c:v", "libx264", "-preset", "veryfast", "-bf", "2", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
            "-c:a:0", "ac3", "-b:a:0", "192k", "-ac:a:0", "2", "-c:a:1", "aac", "-b:a:1", "96k", "-c:s", "srt",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=hun", "-metadata:s:s:0", "language=hun",
            "-metadata:s:a:1", "title=Rendezői kommentár",
            FilmSource);
        await Tools.FfmpegAsync(
            "-f", "lavfi", "-i", "testsrc2=size=720x576:rate=25:duration=12",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12",
            "-c:v", "mpeg2video", "-b:v", "3000k", "-g", "12", "-bf", "2", "-aspect", "4:3", "-pix_fmt", "yuv420p",
            "-c:a", "mp2", "-b:a", "192k", "-ac", "2", "-f", "vob", DvdSource);
        // The first subtitle track is turned into the DVD kind by ffmpeg, the second one stays as it is.
        var pictures = Path.Combine(Folder, "pictures.sup");
        await File.WriteAllBytesAsync(pictures, PictureSubtitles);
        await Tools.FfmpegAsync(
            "-f", "lavfi", "-i", "testsrc2=size=720x576:rate=25:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=6",
            "-fix_sub_duration", "-i", pictures, "-i", pictures,
            "-map", "0:v", "-map", "1:a", "-map", "2:s", "-map", "3:s",
            "-c:v", "mpeg2video", "-b:v", "3000k", "-g", "12", "-bf", "2", "-aspect", "16:9", "-pix_fmt", "yuv420p",
            "-c:a", "mp2", "-b:a", "192k", "-ac", "2", "-c:s:0", "dvdsub", "-c:s:1", "copy",
            "-metadata:s:s:0", "language=ger", "-metadata:s:s:1", "language=eng",
            DiscSource);

        var chunker = new VideoChunker(ffmpeg);
        var options = new ChunkOptions { ChunkSeconds = 4 };
        var output = Path.Combine(Folder, "out");
        Film = await chunker.ChunkAsync(FilmSource, output, FileNameParser.Parse(FilmSource), options);
        Dvd = await chunker.ChunkAsync(DvdSource, output, FileNameParser.Parse(DvdSource), options);
        Disc = await chunker.ChunkAsync(DiscSource, output, FileNameParser.Parse(DiscSource), options);
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(Folder))
            Directory.Delete(Folder, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>A track's chunks put one after the other behind its init file: a file that ffmpeg reads.</summary>
    public string Joined(ChunkResult title, ChunkedTrack track, int? only = null)
    {
        var path = Path.Combine(Folder, $"{Path.GetFileName(title.Folder)}-{track.Id}-{only?.ToString() ?? "all"}.mp4");
        using var file = File.Create(path);
        file.Write(File.ReadAllBytes(Path.Combine(title.Folder, track.InitFile)));
        foreach (var segment in only is { } index ? [track.Segments[index]] : track.Segments)
            file.Write(File.ReadAllBytes(Path.Combine(title.Folder, segment.File)));
        return path;
    }

    /// <summary>The whole title as a stream link sends it: every piece, one after the other.</summary>
    public async Task<string> AsStreamAsync(ChunkResult title, StreamSound mode = StreamSound.Compatible)
    {
        var manifest = title.Manifest;
        byte[] Read(string file) => File.ReadAllBytes(Path.Combine(title.Folder, file));
        var videoSetup = TrackSetup.Parse(Read(manifest.Video.InitFile));
        var videoStream = ElementaryStream.Create(manifest.Video.CodecName, videoSetup)!;
        var sound = PiecePlanner.ChooseSound(manifest, mode);

        var path = Path.Combine(Folder, $"{Path.GetFileName(title.Folder)}-{mode}.ts");
        await using var file = File.Create(path);
        var writer = PipeWriter.Create(file, new StreamPipeWriterOptions(leaveOpen: true));
        for (var index = 0; index < manifest.Video.Segments.Count; index++)
        {
            var plan = PiecePlanner.Plan(manifest, index, sound);
            var video = new TsVideo(videoStream, videoSetup, Read(manifest.Video.Segments[index].File), manifest.Video.DecodeTimes);
            var audio = plan.Sound.Select(s =>
            {
                var setup = TrackSetup.Parse(Read(s.Track.InitFile));
                var chunks = s.Chunks.Select(chunk => (ReadOnlyMemory<byte>)Read(s.Track.Segments[chunk].File)).ToList();
                return new TsAudio(ElementaryStream.Create(s.Track.CodecName, setup)!, setup, chunks, s.Track.Language);
            }).ToList();
            await TsPiece.WriteAsync(writer, video, audio, new TsPieceOptions { From = plan.From, To = plan.To, NextStart = plan.NextStart }, default);
        }
        await writer.CompleteAsync();
        return path;
    }
}

/// <summary>
/// From a video file to chunks and on to the stream link, checked with ffmpeg from the outside:
/// the pictures and the sound that come out are the ones that went in.
/// </summary>
public class ChunkerEndToEndTests(ChunkedTitles titles) : IClassFixture<ChunkedTitles>
{
    [FfmpegFact]
    public void The_name_of_the_file_gives_the_title()
    {
        var film = titles.Film.Manifest;
        Assert.Equal(("My Film", 2019, null), (film.Title, film.Year, film.Series));
        Assert.Equal("My Film (2019).mkv", film.SourceFile);
        Assert.StartsWith("my-film-", Path.GetFileName(titles.Film.Folder));

        var episode = titles.Dvd.Manifest;
        Assert.Equal(("Disc Show", 2, 3), (episode.Series, episode.Season, episode.Episode));
        Assert.StartsWith("disc-show-s02e03-", Path.GetFileName(titles.Dvd.Folder));
    }

    [FfmpegFact]
    public async Task The_video_is_cut_at_key_frames_and_never_compressed_again()
    {
        var video = titles.Film.Manifest.Video;
        Assert.Equal(("h264", 320, 240, 25.0), (video.CodecName, video.Width, video.Height, video.FrameRate));
        Assert.StartsWith("avc1.", video.Codec);
        // A key frame every two seconds and chunks of at least four: 4 + 4 + 4 + 3 seconds.
        Assert.Equal([4.0, 4.0, 4.0, 3.0], video.Segments.Select(s => s.Duration));
        Assert.All(video.Segments, s => Assert.Equal(new FileInfo(Path.Combine(titles.Film.Folder, s.File)).Length, s.Size));

        // Every compressed picture of the chunks is, byte for byte, the one in the source file.
        var source = await Tools.PacketsAsync(titles.FilmSource, "v:0");
        Assert.Equal(375, source.Count);
        Assert.Equal(source, await Tools.PacketsAsync(titles.Joined(titles.Film, video), "v:0"));

        // Each chunk plays on its own: it starts with a key frame.
        for (var index = 0; index < video.Segments.Count; index++)
            Assert.True((await Tools.KeyFramesAsync(titles.Joined(titles.Film, video, index), "v:0"))[0], $"Chunk {index} doesn't start with a key frame.");
    }

    [FfmpegFact]
    public async Task The_full_running_time_is_in_the_manifest()
    {
        var film = titles.Film.Manifest;
        Assert.Equal(15, film.Duration, 3);
        Assert.Equal(await Tools.SecondsAsync(titles.FilmSource), film.Duration, 0.05);
        Assert.Equal(film.Duration, film.Video.Segments.Sum(s => s.Duration), 6);
        // The times in the chunks count from the first thing in the file, and are one second ahead, which the manifest says.
        // Up to ffmpeg 8 the first thing in this file is AAC sound, 23 milliseconds before the first picture.
        // ffmpeg 9 writes the file so that both start together.
        Assert.Equal(1, film.TimeOffset);
        var lead = await Tools.StartAsync(titles.FilmSource, "v:0") - await Tools.StartAsync(titles.FilmSource);
        Assert.InRange(lead, 0, 0.024);
        Assert.Equal(1 + lead, film.Video.FirstTime!.Value, 0.0005);
        Assert.Equal(12, titles.Dvd.Manifest.Duration, 3);
    }

    [FfmpegFact]
    public async Task A_picture_that_starts_after_the_sound_keeps_that_distance()
    {
        // Here the picture starts half a second after the sound, whichever version of ffmpeg makes the file.
        var source = Path.Combine(titles.Folder, "Late Picture (2021).mkv");
        await Tools.FfmpegAsync(
            "-itsoffset", "0.5", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=5",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5",
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "ac3", "-b:a", "192k", source);
        var late = await new VideoChunker(Ffmpeg.Find()!).ChunkAsync(source, Path.Combine(titles.Folder, "late"),
            FileNameParser.Parse(source), new ChunkOptions { ChunkSeconds = 4 });

        var start = await Tools.StartAsync(source);
        var picture = await Tools.StartAsync(source, "v:0") - start;
        var sound = await Tools.StartAsync(source, "a:0") - start;
        Assert.InRange(picture - sound, 0.45, 0.6);
        Assert.Equal(1 + picture, late.Manifest.Video.FirstTime!.Value, 0.0005);
        // The first packet of AC-3 sound holds 5 milliseconds of lead-in. ffmpeg 9 leaves them out of the
        // start that it names for the track, older versions count them in.
        Assert.Equal(1 + sound, late.Manifest.Audio[0].FirstTime!.Value, 0.006);
    }

    [FfmpegFact]
    public async Task Every_sound_track_is_kept_as_it_was_and_AC3_gets_an_AAC_copy_for_browsers()
    {
        var audio = titles.Film.Manifest.Audio;
        Assert.Equal(["a0", "a0c", "a1"], audio.Select(a => a.Id));
        Assert.Equal(["ac3", "aac", "aac"], audio.Select(a => a.CodecName));
        Assert.Equal(["ac-3", "mp4a.40.2", "mp4a.40.2"], audio.Select(a => a.Codec));
        Assert.Equal(["eng", "eng", "hun"], audio.Select(a => a.Language));
        Assert.Equal([null, "a0", null], audio.Select(a => a.CompatibleCopyOf));
        Assert.Equal([true, true, false], audio.Select(a => a.Default));
        // A track with a title of its own keeps it, letter for letter.
        Assert.Equal(["English stereo", "English stereo", "Rendezői kommentár"], audio.Select(a => a.Label));

        // The originals are the source's packets, byte for byte.
        Assert.Equal(await Tools.PacketsAsync(titles.FilmSource, "a:0"), await Tools.PacketsAsync(titles.Joined(titles.Film, audio[0]), "a:0"));
        Assert.Equal(await Tools.PacketsAsync(titles.FilmSource, "a:1"), await Tools.PacketsAsync(titles.Joined(titles.Film, audio[2]), "a:0"));
        // The copy is new AAC of the same length.
        Assert.Equal(["audio aac"], await Tools.TracksAsync(titles.Joined(titles.Film, audio[1])));
        Assert.Equal(15, audio[1].Segments.Sum(s => s.Duration), 0.1);
    }

    [FfmpegFact]
    public async Task The_AAC_copy_can_be_left_out()
    {
        // With the option on, which is how the titles of this class were cut, the DVD's MP2 sound has its copy.
        Assert.Equal(["mp2", "aac"], titles.Dvd.Manifest.Audio.Select(a => a.CodecName));
        Assert.Equal("a0", titles.Dvd.Manifest.Audio[1].CompatibleCopyOf);

        var plain = await new VideoChunker(Ffmpeg.Find()!).ChunkAsync(titles.DvdSource, Path.Combine(titles.Folder, "plain"),
            FileNameParser.Parse(titles.DvdSource), new ChunkOptions { ChunkSeconds = 4, AddCompatibleAudio = false });
        Assert.Equal(["mp2"], plain.Manifest.Audio.Select(a => a.CodecName));
        Assert.False(Directory.Exists(Path.Combine(plain.Folder, "a0c")));
    }

    [FfmpegFact]
    public async Task Sound_that_browsers_play_but_stream_links_can_t_carry_gets_an_AAC_copy_too()
    {
        var source = Path.Combine(titles.Folder, "Concert (2020).mkv");
        await Tools.FfmpegAsync(
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=5",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "flac", source);
        var concert = await new VideoChunker(Ffmpeg.Find()!).ChunkAsync(source, Path.Combine(titles.Folder, "concert"),
            FileNameParser.Parse(source), new ChunkOptions { ChunkSeconds = 4 });

        Assert.Equal(["flac", "aac"], concert.Manifest.Audio.Select(a => a.CodecName));
        Assert.Equal("a0", concert.Manifest.Audio[1].CompatibleCopyOf);
        // The FLAC is untouched. On a stream link, which can't carry it, the copy stands in for it.
        Assert.Equal(await Tools.PacketsAsync(source, "a:0"), await Tools.PacketsAsync(titles.Joined(concert, concert.Manifest.Audio[0]), "a:0"));
        Assert.Equal(["aac"], PiecePlanner.ChooseSound(concert.Manifest, StreamSound.Original).Select(a => a.CodecName));
    }

    [FfmpegFact]
    public async Task Subtitles_are_kept_and_also_written_as_text_for_the_browser()
    {
        var subtitle = Assert.Single(titles.Film.Manifest.Subtitles);
        Assert.Equal(("s0", "subrip", "hun", "Hungarian"), (subtitle.Id, subtitle.CodecName, subtitle.Language, subtitle.Label));

        // The original is what ffmpeg itself takes out of the source file.
        var original = File.ReadAllText(Path.Combine(titles.Film.Folder, subtitle.OriginalFile));
        Assert.Equal(await Tools.RunAsync("ffmpeg", "-v", "error", "-i", titles.FilmSource, "-map", "0:s:0", "-c", "copy", "-f", "srt", "-"), original);
        Assert.Contains("Hello there.", original);
        Assert.Contains("Árvíztűrő tükörfúrógép", original);

        // The text version for the browser has the same lines at the same times.
        var text = File.ReadAllText(Path.Combine(titles.Film.Folder, subtitle.WebVttFile!));
        Assert.StartsWith("WEBVTT", text);
        var times = System.Text.RegularExpressions.Regex.Matches(original, @"\d\d:(\d\d:\d\d),(\d{3}) --> \d\d:(\d\d:\d\d),(\d{3})");
        Assert.Equal(2, times.Count);
        foreach (System.Text.RegularExpressions.Match time in times)
            Assert.Contains($"{time.Groups[1].Value}.{time.Groups[2].Value} --> {time.Groups[3].Value}.{time.Groups[4].Value}", text);
        Assert.Contains("Hello there.", text);
        Assert.Contains("Árvíztűrő tükörfúrógép", text);
    }

    [FfmpegFact]
    public async Task The_picture_subtitles_of_DVDs_and_Blu_rays_are_kept_as_they_are_for_the_player()
    {
        var subtitles = titles.Disc.Manifest.Subtitles;
        Assert.Equal(["dvd_subtitle", "hdmv_pgs_subtitle"], subtitles.Select(s => s.CodecName));
        Assert.Equal(["German", "English"], subtitles.Select(s => s.Label));
        // The player draws both kinds itself, from the files as they were in the source.
        Assert.Equal(["vobsub", "pgs"], subtitles.Select(s => s.PlayerKind));
        Assert.Equal(["s0.original.mks", "s1.original.sup"], subtitles.Select(s => s.PlayerFile));
        Assert.All(subtitles, s => Assert.Null(s.WebVttFile));
        Assert.DoesNotContain(titles.Disc.Warnings, warning => warning.Contains("ubtitle"));

        // The DVD subtitles: every packet is the source's, and the file says in which colours to draw them.
        var dvd = Path.Combine(titles.Disc.Folder, subtitles[0].OriginalFile);
        var packets = await Tools.PacketsAsync(titles.DiscSource, "s:0");
        Assert.Equal(2, packets.Count);
        Assert.Equal(packets, await Tools.PacketsAsync(dvd, "s:0"));
        Assert.Equal(["subtitle dvd_subtitle"], await Tools.TracksAsync(dvd));
        Assert.Contains("palette:", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(dvd)));

        // The Blu-ray subtitles: every part is the source's, byte for byte, at the same time.
        var before = PgsFile.Segments(titles.PictureSubtitles);
        var after = PgsFile.Segments(File.ReadAllBytes(Path.Combine(titles.Disc.Folder, subtitles[1].OriginalFile)));
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Select(s => (s.Type, Convert.ToHexString(s.Content))), after.Select(s => (s.Type, Convert.ToHexString(s.Content))));
        var shift = await Tools.StartAsync(titles.DiscSource);
        Assert.All(before.Zip(after), pair => Assert.Equal(pair.First.Time - shift, pair.Second.Time, 3));
    }

    [FfmpegFact]
    public void A_poster_is_taken_from_the_video()
    {
        Assert.Equal("poster.jpg", titles.Film.Manifest.Poster);
        var poster = File.ReadAllBytes(Path.Combine(titles.Film.Folder, "poster.jpg"));
        Assert.Equal([0xFF, 0xD8], poster[..2]); // A JPEG file.
    }

    [FfmpegFact]
    public async Task DVD_video_is_cut_by_the_chunker_itself_and_decodes_to_the_same_pictures()
    {
        var video = titles.Dvd.Manifest.Video;
        Assert.Equal(("mpeg2video", 720, 576), (video.CodecName, video.Width, video.Height));
        Assert.Equal(16.0 / 15, video.PixelAspect, 4); // A 4:3 picture in 720 by 576 pixels.
        Assert.False(video.DecodeTimes);
        Assert.Contains(titles.Dvd.Warnings, w => w.Contains("software decoder"));
        // A key frame every 12 pictures, so the first cut after four seconds is at 4.32.
        Assert.Equal([4.32, 4.32, 3.36], video.Segments.Select(s => Math.Round(s.Duration, 3)));

        var source = await Tools.PicturesAsync(titles.DvdSource);
        Assert.Equal(300, source.Count);
        Assert.Equal(source, await Tools.PicturesAsync(titles.Joined(titles.Dvd, video)));
        for (var index = 0; index < video.Segments.Count; index++)
            Assert.True((await Tools.KeyFramesAsync(titles.Joined(titles.Dvd, video, index), "v:0"))[0], $"Chunk {index} doesn't start with a key frame.");

        var sound = titles.Dvd.Manifest.Audio[0];
        Assert.Equal(await Tools.PacketsAsync(titles.DvdSource, "a:0"), await Tools.PacketsAsync(titles.Joined(titles.Dvd, sound), "a:0"));
    }

    [FfmpegFact]
    public async Task The_stream_link_carries_the_pictures_and_the_sound_of_the_source_file()
    {
        var stream = await titles.AsStreamAsync(titles.Film);
        // The original AC-3, which TVs decode themselves, and the AAC track.
        Assert.Equal(["video h264", "audio ac3", "audio aac"], await Tools.TracksAsync(stream));
        Assert.Equal(await Tools.PicturesAsync(titles.FilmSource), await Tools.PicturesAsync(stream));
        Assert.Equal(await Tools.PacketsAsync(titles.FilmSource, "a:0"), await Tools.PacketsAsync(stream, "a:0"));
        Assert.Equal((await Tools.PacketsAsync(titles.FilmSource, "a:1")).Count, (await Tools.PacketsAsync(stream, "a:1")).Count);

        // With the setting for AAC only, the copy takes the place of the AC-3.
        Assert.Equal(["video h264", "audio aac", "audio aac"], await Tools.TracksAsync(await titles.AsStreamAsync(titles.Film, StreamSound.Aac)));
    }

    [FfmpegFact]
    public async Task The_stream_link_carries_DVD_video_for_the_TV_s_own_decoder()
    {
        var stream = await titles.AsStreamAsync(titles.Dvd);
        Assert.Equal(["video mpeg2video", "audio mp2"], await Tools.TracksAsync(stream));
        Assert.Equal(await Tools.PicturesAsync(titles.DvdSource), await Tools.PicturesAsync(stream));
        Assert.Equal(await Tools.PacketsAsync(titles.DvdSource, "a:0"), await Tools.PacketsAsync(stream, "a:0"));

        var check = TransportStream.Read(File.ReadAllBytes(stream));
        Assert.Empty(check.Faults);
    }
}
