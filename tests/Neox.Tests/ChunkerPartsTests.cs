using Neox.Shared;
using Neox.Chunker.Core;
using Neox.Server.Streaming;
using Neox.Tests.Support;

namespace Neox.Tests;

public class FileNameParserTests
{
    [Theory]
    [InlineData("Show.Name.S01E02.Pilot.1080p.mkv", "Show Name", 1, 2, "Pilot")]
    [InlineData("My.Show.S01E01.Episode.1.720p.mkv", "My Show", 1, 1, "Episode 1")]
    [InlineData("the_office_s03e12.avi", "the office", 3, 12, "Episode 12")]
    [InlineData("Show 2x05 The Trip.mp4", "Show", 2, 5, "The Trip")]
    public void An_episode_is_read_from_its_file_name(string file, string series, int season, int episode, string title)
    {
        var info = FileNameParser.Parse(file);

        Assert.Equal((series, season, episode, title), (info.Series, info.Season, info.Episode, info.Title));
    }

    [Theory]
    [InlineData("Test Film (2024) 720p.mkv", "Test Film", 2024)]
    [InlineData("Some.Movie.1999.BluRay.x264.mkv", "Some Movie", 1999)]
    [InlineData("Dvd Rip.vob", "Dvd Rip", null)]
    [InlineData("holiday.1080p.web.mp4", "holiday", null)]
    public void A_film_is_read_from_its_file_name(string file, string title, int? year)
    {
        var info = FileNameParser.Parse(file);

        Assert.Equal((title, year), (info.Title, info.Year));
        Assert.Null(info.Series);
    }
}

public class CodedPictureTests
{
    private static byte[] MpegPicture(int type) => [0, 0, 1, 0x00, 0x00, (byte)(type << 3), 0xFF, 0xF8, 0, 0, 1, 0x01, 0x22];

    [Fact]
    public void An_MPEG_2_chunk_can_start_at_an_I_picture_only()
    {
        Assert.True(CodedPicture.IsKey("mpeg2video", MpegPicture(1)));
        Assert.False(CodedPicture.IsKey("mpeg2video", MpegPicture(2)));
        Assert.False(CodedPicture.IsKey("mpeg1video", MpegPicture(3)));
    }

    [Fact]
    public void An_MPEG_2_I_picture_after_its_sequence_header_is_found()
    {
        byte[] data = [0, 0, 1, 0xB3, 0x2D, 0x02, 0x40, 0x33, 0, 0, 1, 0xB8, 0, 8, 0, 0, .. MpegPicture(1)];

        Assert.True(CodedPicture.IsKey("mpeg2video", data));
    }

    [Fact]
    public void A_VC_1_chunk_can_start_where_an_entry_point_comes_before_the_picture()
    {
        byte[] withEntry = [0, 0, 1, 0x0F, 1, 2, 3, 0, 0, 1, 0x0E, 4, 5, 0, 0, 1, 0x0D, 6, 7];
        byte[] frameOnly = [0, 0, 1, 0x0D, 6, 7, 8];

        Assert.True(CodedPicture.IsKey("vc1", withEntry));
        Assert.False(CodedPicture.IsKey("vc1", frameOnly));
    }

    [Fact]
    public void Where_the_data_does_not_say_the_container_is_believed()
    {
        Assert.Null(CodedPicture.IsKey("vc1", [0x12, 0x34, 0x56, 0x78, 0x9A]));
        Assert.Null(CodedPicture.IsKey("h264", [0, 0, 0, 1, 0x65]));
        Assert.Null(CodedPicture.IsKey("mpeg2video", [1, 2, 3, 4]));
    }
}

public sealed class FragmentTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "neox-tests-" + Guid.NewGuid().ToString("N"));

    public FragmentTests() => Directory.CreateDirectory(Path.Combine(_folder, "v"));

    public void Dispose() => Directory.Delete(_folder, true);

    private static async Task<(FragmentReader Reader, List<CodedSample> Samples)> ReadClipAsync()
    {
        var reader = new FragmentReader(new MemoryStream([.. Clip.VideoInit, .. Clip.Video]));
        await reader.ReadHeaderAsync(CancellationToken.None);
        var samples = new List<CodedSample>();
        await foreach (var sample in reader.ReadSamplesAsync(CancellationToken.None))
            samples.Add(sample);
        return (reader, samples);
    }

    [Fact]
    public async Task The_reader_finds_the_header_and_every_picture()
    {
        var (reader, samples) = await ReadClipAsync();

        // Everything before the first pictures is the header: here the init file, and the few bytes that open the chunk file.
        Assert.True(reader.Header.AsSpan(0, Clip.VideoInit.Length).SequenceEqual(Clip.VideoInit));
        Assert.Equal(12800u, reader.TimeScale);
        Assert.Equal(160, samples.Count);
        Assert.True(samples[0].Sync);
        Assert.All(samples.Skip(1), s => Assert.False(s.Sync));
        // 25 pictures a second, the first one a second in.
        Assert.Equal(12800, samples[0].ShowTime);
        Assert.All(samples, s => Assert.Equal(512u, s.Duration));
        // Nearly all of the file is pictures: the rest is the list of their sizes and times.
        Assert.InRange(samples.Sum(s => s.Data.Length), Clip.Video.Length - 4000, Clip.Video.Length);
    }

    [Fact]
    public async Task What_the_chunker_writes_the_server_reads_back_unchanged()
    {
        var (reader, samples) = await ReadClipAsync();
        // Pictures that are shown later than they are decoded, as with B pictures.
        var shifted = samples.Select((s, i) => s with { ShowDelay = i % 3 == 0 ? 1024 : -512 }).ToList();
        using var chunk = new MemoryStream();

        FragmentWriter.Write(chunk, 5, reader.TrackId, shifted);
        var read = TrackSetup.Parse(reader.Header).ReadSamples(chunk.ToArray());

        Assert.Equal(shifted.Count, read.Count);
        for (var i = 0; i < read.Count; i++)
        {
            Assert.Equal(shifted[i].DecodeTime, read[i].DecodeTime);
            Assert.Equal(shifted[i].ShowTime, read[i].ShowTime);
            Assert.Equal(shifted[i].Duration, read[i].Duration);
            Assert.Equal(shifted[i].Sync, read[i].Sync);
            Assert.True(shifted[i].Data.AsSpan().SequenceEqual(read[i].Data.Span));
        }
    }

    [Fact]
    public void Chunks_start_at_key_frames_and_cover_the_whole_video()
    {
        // 25 pictures a second with a key frame every 12 pictures, like a DVD. The two pictures before the first key frame can't be decoded.
        var chunker = new PictureChunker(_folder, "v", "mpeg2video", 90000, 1, 2);
        var pictures = Enumerable.Range(0, 152).Select(i =>
            new CodedSample(90000 + i * 3600L, 3600, 0, false, [0, 0, 1, 0x00, 0x00, (byte)((i >= 2 && (i - 2) % 12 == 0 ? 1 : 2) << 3), (byte)i])).ToList();

        foreach (var picture in pictures)
            chunker.Add(picture);
        var result = chunker.Finish();

        Assert.Equal(2, result.Dropped);
        // A chunk ends before the first key frame that comes two seconds or more after its start: every 60 pictures here.
        Assert.Equal([2.4, 2.4, 1.2], result.Segments.Select(s => s.Duration));
        Assert.Equal(["v/00000.m4s", "v/00001.m4s", "v/00002.m4s"], result.Segments.Select(s => s.File));
        Assert.Equal(1.08, result.FirstTime);
        Assert.All(result.Segments, s => Assert.Equal(new FileInfo(Path.Combine(_folder, s.File)).Length, s.Size));
        Assert.Equal(150 * 0.04, result.Segments.Sum(s => s.Duration), 6);
    }

    [Fact]
    public void A_video_without_a_key_frame_cannot_be_cut()
    {
        var chunker = new PictureChunker(_folder, "v", "mpeg2video", 90000, 1, 2);
        chunker.Add(new CodedSample(0, 3600, 0, false, [0, 0, 1, 0x00, 0x00, 2 << 3, 0]));

        Assert.Throws<InvalidOperationException>(() => chunker.Finish());
    }
}

public class CodecStringTests
{
    [Fact]
    public void The_codec_string_names_what_a_browser_must_be_able_to_play()
    {
        Assert.Equal("avc1.64001F", CodecString.Read(Clip.VideoInit));
        Assert.Equal("mp4a.40.2", CodecString.Read(Clip.SoundInit));
    }
}

public class SubtitleTrackTests
{
    [Theory]
    [InlineData("subrip", "s0.original.srt", "s0.vtt", "text", "s0.vtt")]
    [InlineData("ass", "s0.original.ass", "s0.vtt", "text", "s0.vtt")]
    [InlineData("hdmv_pgs_subtitle", "s0.original.sup", null, "pgs", "s0.original.sup")]
    [InlineData("dvd_subtitle", "s0.original.mks", null, "vobsub", "s0.original.mks")]
    [InlineData("dvb_subtitle", "s0.original.mks", null, null, null)]
    [InlineData("xsub", "s0.original.mks", null, null, null)]
    public void The_player_shows_text_and_the_pictures_of_DVDs_and_Blu_rays(string codec, string original, string? webVtt, string? kind, string? file)
    {
        var track = new SubtitleTrack { Id = "s0", Label = "English", CodecName = codec, OriginalFile = original, WebVttFile = webVtt };
        Assert.Equal(kind, track.PlayerKind);
        Assert.Equal(file, track.PlayerFile);
    }

    [Fact]
    public void What_the_player_needs_is_worked_out_and_not_written_into_the_manifest()
    {
        var manifest = Seed.Manifest("Title") with
        {
            Subtitles = [new SubtitleTrack { Id = "s0", Label = "English", CodecName = "hdmv_pgs_subtitle", OriginalFile = "s0.original.sup" }],
        };
        var json = manifest.ToJson();
        Assert.DoesNotContain("player", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("pgs", MediaManifest.Parse(json).Subtitles[0].PlayerKind);
    }
}
