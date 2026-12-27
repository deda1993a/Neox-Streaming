using Neox.Server.Streaming;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>The video that the server makes itself of a still picture, checked with ffmpeg's decoder from the outside.</summary>
public class StillVideoTests : IDisposable
{
    private const int Width = 320, Height = 192;
    private readonly string _folder = Directory.CreateTempSubdirectory("neox-still-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static List<(long Time, uint Duration)> Times(int count, long first = 12800, uint each = 512) =>
        Enumerable.Range(0, count).Select(i => (first + i * each, each)).ToList();

    /// <summary>A plain ground with what a card has on it: an area of another colour, fine detail, and detail at the edges.</summary>
    private static byte[] Drawing()
    {
        var rgba = new byte[Width * Height * 4];
        void Fill(int left, int top, int width, int height, Func<int, int, (byte R, byte G, byte B)> colour)
        {
            for (var y = top; y < top + height; y++)
            {
                for (var x = left; x < left + width; x++)
                {
                    var (r, g, b) = colour(x, y);
                    (rgba[(y * Width + x) * 4], rgba[(y * Width + x) * 4 + 1], rgba[(y * Width + x) * 4 + 2], rgba[(y * Width + x) * 4 + 3]) = (r, g, b, 255);
                }
            }
        }
        Fill(0, 0, Width, Height, (_, _) => (15, 18, 24));
        // Whole squares of another colour: the ones inside are plain like their neighbours, the ones at its edge are not.
        Fill(64, 32, 96, 64, (_, _) => (79, 140, 255));
        // Detail that ends in the middle of squares, as text does.
        var noise = new Random(7);
        Fill(200, 100, 70, 50, (_, _) => ((byte)noise.Next(256), (byte)noise.Next(256), (byte)noise.Next(256)));
        // One point in the last row of a square, and one in the last column: the squares below and beside must not be guessed from them.
        Fill(24, 127, 1, 1, (_, _) => (255, 255, 255));
        Fill(15, 150, 1, 1, (_, _) => (255, 0, 0));
        // The corners of the picture.
        Fill(0, 0, 3, 3, (_, _) => (200, 10, 10));
        Fill(Width - 2, Height - 2, 2, 2, (_, _) => (10, 200, 10));
        return rgba;
    }

    /// <summary>What ffmpeg's decoder makes of a clip: every picture, as brightness and the two colour layers.</summary>
    private async Task<List<byte[]>> DecodeAsync(byte[] init, byte[] chunk, int width = Width, int height = Height)
    {
        var file = Path.Combine(_folder, $"{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(file, [.. init, .. chunk]);
        var raw = file + ".yuv";
        // A decoder that meets something it can't read stops here with an error.
        await Tools.FfmpegAsync("-xerror", "-err_detect", "explode", "-i", file, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "yuv420p", raw);
        var data = await File.ReadAllBytesAsync(raw);
        var size = width * height * 3 / 2;
        Assert.Equal(0, data.Length % size);
        return Enumerable.Range(0, data.Length / size).Select(i => data.AsSpan(i * size, size).ToArray()).ToList();
    }

    private static byte[] Together(StillPicture picture) => [.. picture.Light, .. picture.Blue, .. picture.Red];

    [FfmpegFact]
    public async Task A_decoder_shows_exactly_the_picture_that_went_in_and_shows_it_again_for_every_picture_after()
    {
        var picture = StillPicture.FromRgba(Drawing(), Width, Height);
        var (init, chunk) = StillClip.Make(picture, 25, 12800, Times(40));

        var shown = await DecodeAsync(init, chunk);

        Assert.Equal(40, shown.Count);
        Assert.All(shown, one => Assert.Equal(Together(picture), one));
    }

    [FfmpegFact]
    public async Task Bytes_that_look_like_the_start_of_a_unit_come_through_unchanged()
    {
        // Three bytes 0 0 1 start a unit of H.264. Points of a picture may well have these values.
        var noise = new Random(3);
        byte Next() => (byte)noise.Next(4);
        var light = Enumerable.Range(0, Width * Height).Select(_ => Next()).ToArray();
        var blue = Enumerable.Range(0, Width * Height / 4).Select(_ => Next()).ToArray();
        var red = Enumerable.Range(0, Width * Height / 4).Select(_ => Next()).ToArray();
        var picture = new StillPicture(Width, Height, light, blue, red);
        var (init, chunk) = StillClip.Make(picture, 25, 12800, Times(3));

        var shown = await DecodeAsync(init, chunk);

        Assert.Equal(3, shown.Count);
        Assert.All(shown, one => Assert.Equal(Together(picture), one));
    }

    [FfmpegFact]
    public async Task A_clip_longer_than_the_count_of_its_pictures_can_hold_still_plays_to_the_end()
    {
        // The pictures after the key picture count up to 255 and then start again at 0.
        var picture = StillPicture.FromRgba(Drawing(), Width, Height);
        var (init, chunk) = StillClip.Make(picture, 25, 12800, Times(300));

        var shown = await DecodeAsync(init, chunk);

        Assert.Equal(300, shown.Count);
        Assert.Equal(Together(picture), shown[^1]);
    }

    [FfmpegFact]
    public async Task The_clip_says_what_it_is()
    {
        var picture = StillPicture.FromRgba(Drawing(), Width, Height);
        var (init, chunk) = StillClip.Make(picture, 25, 12800, Times(25));
        var file = Path.Combine(_folder, "clip.mp4");
        await File.WriteAllBytesAsync(file, [.. init, .. chunk]);

        var said = await Tools.RunAsync("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
            "stream=codec_name,profile,width,height,pix_fmt,color_range,color_space,r_frame_rate,has_b_frames", "-of", "default=nw=1", file);

        Assert.Contains("codec_name=h264", said);
        Assert.Contains("profile=Constrained Baseline", said);
        Assert.Contains($"width={Width}", said);
        Assert.Contains($"height={Height}", said);
        Assert.Contains("pix_fmt=yuv420p", said);
        Assert.Contains("color_range=tv", said);
        Assert.Contains("color_space=bt709", said);
        Assert.Contains("r_frame_rate=25/1", said);
        Assert.Contains("has_b_frames=0", said);
        Assert.Equal(1.0, await Tools.StartAsync(file, "v:0"), 3);
        Assert.Equal([true, .. Enumerable.Repeat(false, 24)], await Tools.KeyFramesAsync(file, "v:0"));
    }

    [Fact]
    public void A_plain_picture_takes_about_a_byte_for_each_square()
    {
        var rgba = new byte[1280 * 720 * 4];
        for (var i = 0; i < rgba.Length; i += 4)
            (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (15, 18, 24, 255);
        var picture = StillPicture.FromRgba(rgba, 1280, 720);

        var key = StillVideo.KeyPicture(picture);

        // 3,600 squares. The first one is written out, which takes 384 bytes.
        Assert.InRange(key.Length, 3600, 3600 + 384 + 64);
        Assert.InRange(StillVideo.SamePicture(picture, 1).Length, 1, 12);
    }

    [Fact]
    public void Only_squares_with_something_on_them_are_written_out()
    {
        var picture = StillPicture.FromRgba(Drawing(), Width, Height);

        var key = StillVideo.KeyPicture(picture);

        // 45 of the 240 squares are written out, at 384 bytes each:
        // 9 at the top and left edge of the coloured area, whose neighbours have another colour, and 10 beside and below it,
        // 20 with the fine detail, the 2 with a single point and the 2 that would be guessed from those points, and the 2 corners.
        // The 15 squares inside the coloured area and the plain ground take a byte or two each.
        Assert.InRange(key.Length, 45 * 384, 45 * 384 + 240 * 2 + 16);
    }

    [Fact]
    public void The_server_reads_the_clip_like_a_chunk_of_a_programme()
    {
        var picture = StillPicture.FromRgba(Drawing(), Width, Height);
        var (init, chunk) = StillClip.Make(picture, 25, 12800, Times(160));

        var setup = TrackSetup.Parse(init);
        var pictures = setup.ReadSamples(chunk);

        Assert.Equal(12800u, setup.TimeScale);
        Assert.Equal("avc1", setup.Format);
        Assert.NotNull(ElementaryStream.Create("h264", setup));
        Assert.Equal(160, pictures.Count);
        Assert.Equal(Enumerable.Range(0, 160).Select(i => 12800L + i * 512), pictures.Select(p => p.DecodeTime));
        Assert.All(pictures, p => Assert.Equal((p.DecodeTime, 512u), (p.ShowTime, p.Duration)));
        Assert.Equal([true, .. Enumerable.Repeat(false, 159)], pictures.Select(p => p.Sync));
        // Every picture is one unit behind its length.
        Assert.All(pictures, p => Assert.Equal(p.Data.Length - 4, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(p.Data.Span)));
    }

    [Fact]
    public void A_picture_must_be_made_of_whole_squares()
    {
        Assert.Throws<ArgumentException>(() => StillPicture.FromRgba(new byte[100 * 64 * 4], 100, 64));
        Assert.Throws<ArgumentException>(() => StillPicture.FromRgba(new byte[10], 32, 32));
    }

    [Fact]
    public void Colours_are_those_of_hd_video()
    {
        // One plain colour per picture: black, white, and the three pure colours.
        (byte R, byte G, byte B, int Light, int Blue, int Red)[] colours =
        [
            (0, 0, 0, 16, 128, 128), (255, 255, 255, 235, 128, 128),
            (255, 0, 0, 63, 102, 240), (0, 255, 0, 173, 42, 26), (0, 0, 255, 32, 240, 118),
        ];
        foreach (var (r, g, b, light, blue, red) in colours)
        {
            var rgba = new byte[16 * 16 * 4];
            for (var i = 0; i < rgba.Length; i += 4)
                (rgba[i], rgba[i + 1], rgba[i + 2]) = (r, g, b);

            var picture = StillPicture.FromRgba(rgba, 16, 16);

            Assert.All(picture.Light, value => Assert.Equal(light, value));
            Assert.All(picture.Blue, value => Assert.Equal(blue, value));
            Assert.All(picture.Red, value => Assert.Equal(red, value));
        }
    }
}
