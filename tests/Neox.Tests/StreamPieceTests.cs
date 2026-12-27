using System.IO.Pipelines;
using Neox.Server.Streaming;
using Neox.Shared;
using Neox.Tests.Support;

namespace Neox.Tests;

public class StreamPieceTests
{
    private const int VideoPid = 0x100, SoundPid = 0x20A;
    private const long Second = 90000;
    private static readonly byte[] PictureStart = [0, 0, 0, 1, 0x09];

    private static async Task<byte[]> RoundAsync(int index = 0, int? keepMs = null, double? startsAt = null, int mapVersion = 0, bool jump = false, StillPicture? picture = null)
    {
        using var buffer = new MemoryStream();
        var writer = PipeWriter.Create(buffer, new StreamPipeWriterOptions(leaveOpen: true));
        var filler = new Filler();
        var size = await filler.WriteAsync(writer, index, keepMs, startsAt, mapVersion, jump, picture is null ? null : filler.Clip(picture), CancellationToken.None);
        await writer.CompleteAsync();
        Assert.Equal(buffer.Length, size);
        return buffer.ToArray();
    }

    [Fact]
    public async Task A_piece_is_a_sound_transport_stream()
    {
        var stream = TransportStream.Read(await RoundAsync());

        Assert.Empty(stream.Faults);
        var (version, tracks) = Assert.Single(stream.Maps);
        Assert.Equal(0, version);
        // H.264 video and AAC sound, with the clock on the video.
        Assert.Equal([(VideoPid, 0x1B, (string?)null), (SoundPid, 0x0F, null)], tracks);
        Assert.Equal(VideoPid, stream.ClockPid);
    }

    [Fact]
    public async Task A_piece_carries_every_picture_and_sound_frame_of_its_chunk()
    {
        var stream = TransportStream.Read(await RoundAsync());

        var pictures = stream.Of(VideoPid).ToList();
        Assert.Equal(160, pictures.Count);
        Assert.Equal(160, stream.Count(VideoPid, PictureStart));
        // The first picture is shown ten seconds after the chunk's own time of one second, then one every 25th of a second.
        Assert.Equal(11 * Second, pictures[0].ShowTime);
        Assert.All(pictures.Zip(pictures.Skip(1)), pair => Assert.Equal(3600, pair.Second.ShowTime - pair.First.ShowTime));
        // 300 sound frames, each with the seven bytes that say what it is.
        Assert.Equal(300, stream.Count(SoundPid, [0xFF, 0xF1, 0x4C, 0x80]));
        Assert.Equal(11 * Second, stream.Of(SoundPid).First().ShowTime);
    }

    [Fact]
    public async Task The_clock_runs_ahead_of_the_pictures_and_never_back()
    {
        var stream = TransportStream.Read(await RoundAsync());

        Assert.Equal(160, stream.Clocks.Count);
        Assert.Equal(11 * Second - 63000, stream.Clocks[0]);
        Assert.All(stream.Clocks.Zip(stream.Clocks.Skip(1)), pair => Assert.Equal(3600, pair.Second - pair.First));
    }

    [Fact]
    public async Task Every_counter_ends_on_a_full_round_so_pieces_join_up()
    {
        var first = await RoundAsync(0);
        var second = await RoundAsync(1);

        Assert.All(TransportStream.Read(first).PacketsPerPid.Values, count => Assert.Equal(0, count % 16));
        var joined = TransportStream.Read([.. first, .. second]);
        Assert.Empty(joined.Faults);
    }

    [Fact]
    public async Task One_round_of_the_still_clip_follows_the_other_without_a_seam()
    {
        var joined = TransportStream.Read([.. await RoundAsync(3), .. await RoundAsync(4)]);

        var pictures = joined.Of(VideoPid).ToList();
        Assert.Equal(320, pictures.Count);
        Assert.Equal(11 * Second + 3 * 576000, pictures[0].ShowTime);
        Assert.All(pictures.Zip(pictures.Skip(1)), pair => Assert.Equal(3600, pair.Second.ShowTime - pair.First.ShowTime));

        // Sound packets hold a few frames each. Across the seam the times go on as inside a round: 1,920 ticks a frame.
        var sound = joined.Of(SoundPid).ToList();
        Assert.Equal(600, joined.Count(SoundPid, [0xFF, 0xF1, 0x4C, 0x80]));
        Assert.All(sound.Zip(sound.Skip(1)), pair => Assert.Equal(0, (pair.Second.ShowTime - pair.First.ShowTime) % 1920));
        Assert.Equal(11 * Second + 4 * 576000, sound.First(u => u.ShowTime >= 11 * Second + 4 * 576000).ShowTime);
    }

    [Fact]
    public async Task After_two_hours_the_times_of_the_still_clip_start_again()
    {
        var stream = TransportStream.Read(await RoundAsync(Filler.Rounds + 2));

        Assert.Equal(11 * Second + 2 * 576000, stream.Of(VideoPid).First().ShowTime);
    }

    [Fact]
    public async Task A_piece_can_be_cut_off_where_the_next_programme_starts()
    {
        var stream = TransportStream.Read(await RoundAsync(keepMs: 2500));

        Assert.Empty(stream.Faults);
        // Pictures and sound that start before 2.5 seconds: 63 pictures, 118 sound frames.
        Assert.Equal(63, stream.Of(VideoPid).Count());
        Assert.Equal(118, stream.Count(SoundPid, [0xFF, 0xF1, 0x4C, 0x80]));
        Assert.All(stream.PacketsPerPid.Values, count => Assert.Equal(0, count % 16));
    }

    [Fact]
    public async Task In_one_long_stream_the_times_follow_the_clock_of_the_channel()
    {
        var stream = TransportStream.Read(await RoundAsync(index: 7, startsAt: 100, mapVersion: 5, jump: true));

        Assert.Empty(stream.Faults);
        Assert.Equal(110 * Second, stream.Of(VideoPid).First().ShowTime);
        Assert.Equal(5, Assert.Single(stream.Maps).Version);
        // The first packet of each track says that the times jump here.
        Assert.True(stream.Of(VideoPid).First().Jump);
        Assert.True(stream.Of(SoundPid).First().Jump);
        Assert.All(stream.Of(VideoPid).Skip(1), u => Assert.False(u.Jump));
    }

    /// <summary>A picture as a card has it: a plain ground with some detail on it.</summary>
    private static StillPicture CardPicture()
    {
        var rgba = new byte[1280 * 720 * 4];
        var noise = new Random(5);
        for (var y = 0; y < 720; y++)
        {
            for (var x = 0; x < 1280; x++)
            {
                var detail = x is >= 224 and < 700 && y is >= 300 and < 340;
                var at = (y * 1280 + x) * 4;
                (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = detail
                    ? ((byte)noise.Next(256), (byte)noise.Next(256), (byte)noise.Next(256), (byte)255)
                    : ((byte)15, (byte)18, (byte)24, (byte)255);
            }
        }
        return StillPicture.FromRgba(rgba, 1280, 720);
    }

    [Fact]
    public async Task A_round_that_shows_a_card_is_built_like_a_round_with_the_built_in_picture()
    {
        var card = TransportStream.Read(await RoundAsync(picture: CardPicture()));
        var builtIn = TransportStream.Read(await RoundAsync());

        Assert.Empty(card.Faults);
        Assert.Equal(builtIn.Maps.Single().Tracks, card.Maps.Single().Tracks);
        Assert.Equal(VideoPid, card.ClockPid);
        // 160 pictures at the same times, and the same silence, byte for byte.
        Assert.Equal(160, card.Count(VideoPid, PictureStart));
        Assert.Equal(builtIn.Of(VideoPid).Select(u => (u.ShowTime, u.DecodeTime)), card.Of(VideoPid).Select(u => (u.ShowTime, u.DecodeTime)));
        Assert.Equal(builtIn.Clocks, card.Clocks);
        Assert.Equal(builtIn.Payload[SoundPid].ToArray(), card.Payload[SoundPid].ToArray());
        Assert.All(card.PacketsPerPid.Values, count => Assert.Equal(0, count % 16));
    }

    [Fact]
    public async Task Rounds_that_show_a_card_join_up_and_can_be_cut_off_like_the_others()
    {
        var picture = CardPicture();

        var joined = TransportStream.Read([.. await RoundAsync(3, picture: picture), .. await RoundAsync(4, picture: picture)]);
        Assert.Empty(joined.Faults);
        var pictures = joined.Of(VideoPid).ToList();
        Assert.Equal(320, pictures.Count);
        Assert.Equal(11 * Second + 3 * 576000, pictures[0].ShowTime);
        Assert.All(pictures.Zip(pictures.Skip(1)), pair => Assert.Equal(3600, pair.Second.ShowTime - pair.First.ShowTime));

        var cut = TransportStream.Read(await RoundAsync(keepMs: 2500, picture: picture));
        Assert.Empty(cut.Faults);
        Assert.Equal(63, cut.Of(VideoPid).Count());
        Assert.Equal(118, cut.Count(SoundPid, [0xFF, 0xF1, 0x4C, 0x80]));
        Assert.All(cut.PacketsPerPid.Values, count => Assert.Equal(0, count % 16));
    }

    [FfmpegFact]
    public async Task A_player_shows_the_card_exactly_as_it_was_drawn_in_every_picture_of_its_rounds()
    {
        var picture = CardPicture();
        var folder = Directory.CreateTempSubdirectory("neox-card-").FullName;
        try
        {
            // Two rounds as the plain stream sends them, the second one cut short.
            var file = Path.Combine(folder, "rounds.ts");
            await File.WriteAllBytesAsync(file, [.. await RoundAsync(0, startsAt: 0, picture: picture), .. await RoundAsync(1, keepMs: 2000, startsAt: 6.4, picture: picture)]);

            // ffmpeg decodes every picture and gives a checksum of what it shows.
            var expected = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData([.. picture.Light, .. picture.Blue, .. picture.Red]));
            var shown = await Tools.PicturesAsync(file);
            Assert.Equal(160 + 50, shown.Count);
            Assert.All(shown, checksum => Assert.Equal(expected, checksum));
            Assert.Equal(["video h264", "audio aac"], await Tools.TracksAsync(file));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Even_sound_times_stay_as_they_are()
    {
        var times = Enumerable.Range(0, 200).Select(i => 48000L + i * 1024).ToArray();

        var even = TsPiece.EvenTimes(times, 48000);

        Assert.Equal(times.Select(t => t * 90000 / 48000), even);
    }

    [Fact]
    public void A_sound_frame_that_a_DVD_file_stamped_a_frame_late_is_put_back_in_line()
    {
        // What ffmpeg reads from a VOB now and then: one frame takes the time of the next, which then comes a tick later.
        var times = Enumerable.Range(0, 188).Select(i => 48225L + i * 1536).ToArray();
        times[60] += 1536;
        times[61] += 1;

        var even = TsPiece.EvenTimes(times, 48000);

        Assert.All(even.Zip(even.Skip(1)), pair => Assert.Equal(2880, pair.Second - pair.First));
        Assert.Equal((48225L * 90000 + 24000) / 48000, even[0]);
    }

    [Fact]
    public void A_wrong_time_on_the_first_frame_of_a_piece_is_put_right_too()
    {
        var times = Enumerable.Range(0, 100).Select(i => 10_000L + i * 1536).ToArray();
        times[0] += 1536;
        times[1] += 1;

        var even = TsPiece.EvenTimes(times, 48000);

        Assert.Equal(10_000L * 90000 / 48000, even[0]);
        Assert.Equal(2880, even[1] - even[0]);
    }

    [Fact]
    public void Sound_times_that_Matroska_rounded_to_milliseconds_become_even()
    {
        // AAC frames of 1,024 samples at 48 kHz are 21.33 ms long. Matroska writes 21, 21, 22.
        var times = Enumerable.Range(0, 280).Select(i => (long)Math.Round(i * 1024 / 48.0)).ToArray();

        var even = TsPiece.EvenTimes(times, 1000);

        var steps = even.Zip(even.Skip(1)).Select(pair => pair.Second - pair.First).ToList();
        Assert.All(steps, step => Assert.InRange(step, 1919, 1921));
        Assert.InRange(Math.Abs(even[^1] - even[0] - 279 * 1920), 0, 10);
    }

    [Fact]
    public void A_real_gap_in_the_sound_is_left_alone()
    {
        var times = Enumerable.Range(0, 100).Select(i => i * 1024L + (i >= 40 ? 48000 : 0)).ToArray();

        var even = TsPiece.EvenTimes(times, 48000);

        Assert.Equal(times.Select(t => t * 90000 / 48000), even);
    }

    [Fact]
    public void A_handful_of_frames_is_too_few_to_even_out()
    {
        long[] times = [0, 1024, 3072, 3073, 4096];

        Assert.Equal([0, 1920, 5760, 5762, 7680], TsPiece.EvenTimes(times, 48000));
    }
}

public class PiecePlannerTests
{
    private static AudioTrack Track(string id, string codec, string? copyOf = null, bool isDefault = false, double? first = 1) => new()
    {
        Id = id, Codec = codec, CodecName = codec, InitFile = $"{id}/init.mp4", Label = id, Default = isDefault, CompatibleCopyOf = copyOf, FirstTime = first,
        Segments = [new Segment($"{id}/0.m4s", 6, 1), new Segment($"{id}/1.m4s", 6, 1), new Segment($"{id}/2.m4s", 6, 1), new Segment($"{id}/3.m4s", 2, 1)],
    };

    private static MediaManifest Manifest(params AudioTrack[] audio) => new()
    {
        Id = "x", Title = "Film", Duration = 20, TimeOffset = 1, Audio = audio,
        Video = new VideoTrack
        {
            Id = "v", Codec = "avc1.64001F", CodecName = "h264", InitFile = "v/init.mp4", FirstTime = 1.04,
            Segments = [new Segment("v/0.m4s", 6.4, 1), new Segment("v/1.m4s", 6.4, 1), new Segment("v/2.m4s", 7.2, 1)],
        },
    };

    private static readonly MediaManifest Film = Manifest(
        Track("a0", "ac3", isDefault: true), Track("a1", "aac", copyOf: "a0"),
        Track("a2", "dts"), Track("a3", "aac", copyOf: "a2"),
        Track("a4", "flac"), Track("a5", "aac", copyOf: "a4"),
        Track("a6", "aac"), Track("a7", "opus"));

    [Fact]
    public void By_default_the_original_sound_goes_out_except_where_TVs_cannot_decode_it()
    {
        var chosen = PiecePlanner.ChooseSound(Film, StreamSound.Compatible);

        // AC-3 as it is, the AAC copy for DTS and for FLAC, AAC as it is. Opus without a copy can't be carried.
        Assert.Equal(["a0", "a3", "a5", "a6"], chosen.Select(t => t.Id));
    }

    [Fact]
    public void A_player_that_decodes_everything_gets_the_original_sound()
    {
        var chosen = PiecePlanner.ChooseSound(Film, StreamSound.Original);

        Assert.Equal(["a0", "a2", "a5", "a6"], chosen.Select(t => t.Id));
    }

    [Fact]
    public void A_player_that_only_decodes_AAC_gets_the_copies()
    {
        var chosen = PiecePlanner.ChooseSound(Film, StreamSound.Aac);

        Assert.Equal(["a1", "a3", "a5", "a6"], chosen.Select(t => t.Id));
    }

    [Fact]
    public void The_default_track_comes_first()
    {
        var manifest = Manifest(Track("a0", "aac"), Track("a1", "ac3", isDefault: true));

        Assert.Equal(["a1", "a0"], PiecePlanner.ChooseSound(manifest, StreamSound.Compatible).Select(t => t.Id));
    }

    [Fact]
    public void A_piece_takes_the_sound_between_the_start_of_its_chunk_and_the_start_of_the_next()
    {
        var sound = PiecePlanner.ChooseSound(Film, StreamSound.Compatible);

        var first = PiecePlanner.Plan(Film, 0, sound);
        var middle = PiecePlanner.Plan(Film, 1, sound);
        var last = PiecePlanner.Plan(Film, 2, sound);

        Assert.Equal((1.04, double.NegativeInfinity, 7.44), (first.Start, first.From, first.To));
        Assert.Equal(7.44, first.NextStart);
        Assert.Equal((7.44, 7.44, 13.84), (middle.Start, middle.From, Math.Round(middle.To, 6)));
        Assert.Equal((13.84, double.PositiveInfinity), (Math.Round(last.From, 6), last.To));
        Assert.Null(last.NextStart);

        // Sound chunks start at 1, 7, 13 and 19 seconds. The video chunk from 7.44 to 13.84 needs the second and third.
        Assert.Equal([0, 1], first.Sound[0].Chunks);
        Assert.Equal([1, 2], middle.Sound[0].Chunks);
        Assert.Equal([2, 3], last.Sound[0].Chunks);
    }

    [Fact]
    public void Chunk_starts_add_up_from_the_first_time_of_the_track()
    {
        var starts = PiecePlanner.Starts(Film.Video, Film.TimeOffset);

        Assert.Equal([1.04, 7.44, 13.84, 21.04], starts.Select(s => Math.Round(s, 6)));
    }
}
