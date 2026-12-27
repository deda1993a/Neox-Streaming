using System.Buffers.Binary;

namespace Neox.Server.Streaming;

/// <summary>A picture the way video carries it: brightness for every point, and colour for every two by two points.</summary>
/// <param name="Width">In points. A multiple of 16, as is <paramref name="Height"/>.</param>
public sealed record StillPicture(int Width, int Height, byte[] Light, byte[] Blue, byte[] Red)
{
    /// <summary>Turns a picture of red, green, blue and one more byte per point into video's form, in the colours of HD video.</summary>
    public static StillPicture FromRgba(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || width % 16 != 0 || height % 16 != 0)
            throw new ArgumentException("The width and the height of a still picture are multiples of 16.");
        if (rgba.Length != width * height * 4)
            throw new ArgumentException("The picture has another size than its width and height say.");

        var light = new byte[width * height];
        var blue = new byte[width * height / 4];
        var red = new byte[width * height / 4];
        for (int i = 0, p = 0; i < light.Length; i++, p += 4)
            light[i] = (byte)(16 + ((11966 * rgba[p] + 40254 * rgba[p + 1] + 4064 * rgba[p + 2] + 32768) >> 16));

        var half = width / 2;
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < half; x++)
            {
                // The colour of four points together.
                var a = (y * 2 * width + x * 2) * 4;
                var b = a + width * 4;
                var r = rgba[a] + rgba[a + 4] + rgba[b] + rgba[b + 4];
                var g = rgba[a + 1] + rgba[a + 5] + rgba[b + 1] + rgba[b + 5];
                var bl = rgba[a + 2] + rgba[a + 6] + rgba[b + 2] + rgba[b + 6];
                blue[y * half + x] = (byte)(128 + ((-6595 * r - 22189 * g + 28784 * bl + 131072) >> 18));
                red[y * half + x] = (byte)(128 + ((28784 * r - 26145 * g - 2639 * bl + 131072) >> 18));
            }
        }
        return new StillPicture(width, height, light, blue, red);
    }
}

/// <summary>
/// Makes H.264 video of one still picture: the picture itself once, and after it pictures that only say "the same again".
/// </summary>
/// <remarks>
/// This is not a video encoder that makes pictures small. It writes the two simplest things H.264 knows.
/// A square of 16 by 16 points that has one colour, like its neighbours, takes a byte: "as beside me".
/// Every other square is written out point by point, unchanged. A picture of text on a plain ground
/// is mostly plain squares, so it stays small, and what a player shows is exactly the picture that went in.
/// Programmes are never touched by this: they are sent as their chunks hold them.
/// </remarks>
public static class StillVideo
{
    /// <summary>The pictures after a key picture count up to this and start again.</summary>
    private const int FrameNumberBits = 8;

    /// <summary>
    /// The settings of the video, which a decoder reads first: the simplest profile, the size, and that the pictures
    /// come in the order they are shown.
    /// </summary>
    public static byte[] SequenceSettings(int width, int height, int picturesPerSecond)
    {
        var bits = new BitWriter();
        bits.Write(66, 8);          // Baseline profile,
        bits.Write(0b1100_0000, 8); // without the parts of it that few decoders have.
        bits.Write(41, 8);          // Level 4.1: this allows a picture that is written out in full.
        bits.Golomb(0);             // The number of these settings.
        bits.Golomb(FrameNumberBits - 4);
        bits.Golomb(2);             // Pictures are shown in the order they come.
        bits.Golomb(1);             // A picture needs one earlier picture at most.
        bits.Write(0, 1);
        bits.Golomb((uint)(width / 16 - 1));
        bits.Golomb((uint)(height / 16 - 1));
        bits.Write(1, 1);           // Whole pictures, no half pictures.
        bits.Write(1, 1);
        bits.Write(0, 1);           // Nothing is cut off the edges.

        bits.Write(1, 1);           // More about the picture follows.
        bits.Write(1, 1);
        bits.Write(1, 8);           // Square points.
        bits.Write(0, 1);
        bits.Write(1, 1);
        bits.Write(5, 3);
        bits.Write(0, 1);           // Black is 16 and white 235, as on TV.
        bits.Write(1, 1);
        bits.Write(1, 8);           // The colours of HD video (BT.709), three times over.
        bits.Write(1, 8);
        bits.Write(1, 8);
        bits.Write(0, 1);
        bits.Write(1, 1);           // The speed: two ticks a picture.
        bits.Write(1, 32);
        bits.Write((uint)picturesPerSecond * 2, 32);
        bits.Write(1, 1);
        bits.Write(0, 1);
        bits.Write(0, 1);
        bits.Write(0, 1);
        bits.Write(1, 1);           // A decoder may show each picture at once and keeps only one.
        bits.Write(1, 1);
        bits.Golomb(0);
        bits.Golomb(0);
        bits.Golomb(16);
        bits.Golomb(16);
        bits.Golomb(0);
        bits.Golomb(1);
        return bits.Unit(0x67);
    }

    /// <summary>The settings that go with every picture.</summary>
    public static byte[] PictureSettings()
    {
        var bits = new BitWriter();
        bits.Golomb(0);
        bits.Golomb(0);
        bits.Write(0, 1); // The simple way of writing numbers.
        bits.Write(0, 1);
        bits.Golomb(0);
        bits.Golomb(0);
        bits.Golomb(0);
        bits.Write(0, 1);
        bits.Write(0, 2);
        bits.SignedGolomb(0);
        bits.SignedGolomb(0);
        bits.SignedGolomb(0);
        bits.Write(1, 1); // Each picture says whether its squares are smoothed at the edges.
        bits.Write(0, 1);
        bits.Write(0, 1);
        return bits.Unit(0x68);
    }

    /// <summary>The picture itself. A decoder can start with it.</summary>
    public static byte[] KeyPicture(StillPicture picture)
    {
        var (across, down) = (picture.Width / 16, picture.Height / 16);
        var bits = new BitWriter(across * down * 2 + 4096);
        bits.Golomb(0);
        bits.Golomb(7);                  // A picture that needs no other.
        bits.Golomb(0);
        bits.Write(0, FrameNumberBits);
        bits.Golomb(0);
        bits.Write(0, 1);
        bits.Write(0, 1);
        bits.SignedGolomb(0);
        bits.Golomb(1);                  // No smoothing: the points stay as they are.

        var written = new bool[across * down];
        Span<byte> square = stackalloc byte[384];
        for (var row = 0; row < down; row++)
        {
            for (var column = 0; column < across; column++)
            {
                var at = row * across + column;
                if (IsAsBeside(picture, column, row))
                {
                    // "One colour, the one of my neighbours." How the last part is written depends on
                    // whether the squares to the left and above were written out.
                    bits.Golomb(3);
                    bits.Golomb(0);
                    bits.SignedGolomb(0);
                    var (left, above) = (column > 0, row > 0);
                    var countLeft = left && written[at - 1] ? 16 : 0;
                    var countAbove = above && written[at - across] ? 16 : 0;
                    var count = left && above ? (countLeft + countAbove + 1) >> 1 : left ? countLeft : countAbove;
                    if (count < 2)
                        bits.Write(1, 1);
                    else
                        bits.Write(0b000011, 6);
                    continue;
                }

                written[at] = true;
                bits.Golomb(25);
                bits.Align();
                for (var y = 0; y < 16; y++)
                    picture.Light.AsSpan((row * 16 + y) * picture.Width + column * 16, 16).CopyTo(square[(y * 16)..]);
                for (var y = 0; y < 8; y++)
                {
                    var from = (row * 8 + y) * (picture.Width / 2) + column * 8;
                    picture.Blue.AsSpan(from, 8).CopyTo(square[(256 + y * 8)..]);
                    picture.Red.AsSpan(from, 8).CopyTo(square[(320 + y * 8)..]);
                }
                bits.Bytes(square);
            }
        }
        return bits.Unit(0x65);
    }

    /// <summary>A picture that is the one before it again.</summary>
    /// <param name="number">Which picture it is after the key picture, from 1.</param>
    public static byte[] SamePicture(StillPicture picture, int number)
    {
        var bits = new BitWriter();
        bits.Golomb(0);
        bits.Golomb(5); // A picture that is made from the one before it.
        bits.Golomb(0);
        bits.Write((uint)number & ((1 << FrameNumberBits) - 1), FrameNumberBits);
        bits.Write(0, 1);
        bits.Write(0, 1);
        bits.Write(0, 1);
        bits.SignedGolomb(0);
        bits.Golomb(1);
        bits.Golomb((uint)(picture.Width / 16 * (picture.Height / 16))); // Every square is skipped: it stays as it was.
        return bits.Unit(0x41);
    }

    /// <summary>
    /// True when the square has one colour and a decoder that guesses it from the points beside it gets that colour.
    /// It guesses the average of the row above and the column to the left.
    /// </summary>
    private static bool IsAsBeside(StillPicture picture, int column, int row)
    {
        if (column == 0 && row == 0)
            return false; // Nothing to guess from.
        var (width, half) = (picture.Width, picture.Width / 2);
        var (x, y) = (column * 16, row * 16);
        var (cx, cy) = (column * 8, row * 8);
        var light = picture.Light[y * width + x];
        var blue = picture.Blue[cy * half + cx];
        var red = picture.Red[cy * half + cx];

        // The square itself, with the row above it when there is one.
        for (var line = row > 0 ? -1 : 0; line < 16; line++)
        {
            if (picture.Light.AsSpan((y + line) * width + x, 16).ContainsAnyExcept(light))
                return false;
        }
        for (var line = row > 0 ? -1 : 0; line < 8; line++)
        {
            var from = (cy + line) * half + cx;
            if (picture.Blue.AsSpan(from, 8).ContainsAnyExcept(blue) || picture.Red.AsSpan(from, 8).ContainsAnyExcept(red))
                return false;
        }
        if (column == 0)
            return true;
        // The column to the left.
        for (var line = 0; line < 16; line++)
        {
            if (picture.Light[(y + line) * width + x - 1] != light)
                return false;
        }
        for (var line = 0; line < 8; line++)
        {
            var at = (cy + line) * half + cx - 1;
            if (picture.Blue[at] != blue || picture.Red[at] != red)
                return false;
        }
        return true;
    }

    /// <summary>Collects bits, and wraps them up as one unit of H.264.</summary>
    private sealed class BitWriter(int capacity = 64)
    {
        private byte[] _bytes = new byte[capacity];
        private int _count;
        private int _free = 8; // Bits that are free in the last byte.

        public void Write(uint value, int bits)
        {
            while (bits > 0)
            {
                if (_free == 8)
                    Grow(1);
                var take = Math.Min(bits, _free);
                var part = (value >> (bits - take)) & ((1u << take) - 1);
                _bytes[_count] |= (byte)(part << (_free - take));
                bits -= take;
                _free -= take;
                if (_free == 0)
                {
                    _count++;
                    _free = 8;
                }
            }
        }

        /// <summary>A number in the form that small numbers take few bits in.</summary>
        public void Golomb(uint value)
        {
            var length = 32 - int.LeadingZeroCount((int)(value + 1));
            Write(0, length - 1);
            Write(value + 1, length);
        }

        public void SignedGolomb(int value) => Golomb(value > 0 ? (uint)(value * 2 - 1) : (uint)(-value * 2));

        /// <summary>Fills the last byte with zeros.</summary>
        public void Align()
        {
            if (_free < 8)
            {
                _count++;
                _free = 8;
            }
        }

        public void Bytes(ReadOnlySpan<byte> data)
        {
            Align();
            Grow(data.Length);
            data.CopyTo(_bytes.AsSpan(_count));
            _count += data.Length;
        }

        /// <summary>The unit: its first byte, then the bits, closed with a one.</summary>
        public byte[] Unit(byte first)
        {
            Write(1, 1);
            Align();
            // Three bytes 0 0 1 mark the start of a unit, so inside a unit a 3 goes between two zeros and a byte up to 3.
            var extra = 0;
            for (int i = 0, zeros = 0; i < _count; i++)
            {
                if (zeros >= 2 && _bytes[i] <= 3)
                {
                    extra++;
                    zeros = 0;
                }
                zeros = _bytes[i] == 0 ? zeros + 1 : 0;
            }
            var unit = new byte[1 + _count + extra];
            unit[0] = first;
            for (int i = 0, zeros = 0, at = 1; i < _count; i++)
            {
                if (zeros >= 2 && _bytes[i] <= 3)
                {
                    unit[at++] = 3;
                    zeros = 0;
                }
                unit[at++] = _bytes[i];
                zeros = _bytes[i] == 0 ? zeros + 1 : 0;
            }
            return unit;
        }

        private void Grow(int more)
        {
            // The byte that is being filled counts too.
            if (_count + more + 1 > _bytes.Length)
                Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _count + more + 1));
        }
    }
}

/// <summary>
/// Wraps the video of a still picture the way the chunker wraps a programme: an init file and one chunk.
/// The server then sends it like any other chunk.
/// </summary>
public static class StillClip
{
    /// <param name="timeScale">How many ticks a second the times count in.</param>
    /// <param name="times">When each picture of the clip is shown, in ticks, and how long. The first is the key picture.</param>
    public static (byte[] Init, byte[] Chunk) Make(StillPicture picture, int picturesPerSecond, uint timeScale, IReadOnlyList<(long Time, uint Duration)> times)
    {
        var sequence = StillVideo.SequenceSettings(picture.Width, picture.Height, picturesPerSecond);
        var settings = StillVideo.PictureSettings();
        var pictures = new byte[times.Count][];
        for (var i = 0; i < pictures.Length; i++)
            pictures[i] = i == 0 ? StillVideo.KeyPicture(picture) : StillVideo.SamePicture(picture, i);
        return (Init(picture, timeScale, sequence, settings), Chunk(pictures, times));
    }

    private static byte[] Init(StillPicture picture, uint timeScale, byte[] sequence, byte[] settings)
    {
        byte[] matrix = [.. U32(0x10000), .. new byte[12], .. U32(0x10000), .. new byte[12], .. U32(0x40000000)];
        var coding = Box("avcC", [1, sequence[1], sequence[2], sequence[3], 0xFF, 0xE1, .. U16(sequence.Length), .. sequence, 1, .. U16(settings.Length), .. settings]);
        var entry = Box("avc1",
        [
            .. new byte[6], .. U16(1), .. new byte[16], .. U16(picture.Width), .. U16(picture.Height), .. U32(0x480000), .. U32(0x480000),
            .. new byte[4], .. U16(1), .. new byte[32], .. U16(24), 0xFF, 0xFF, .. coding,
        ]);
        var table = Box("stbl",
        [
            .. Box("stsd", [.. new byte[4], .. U32(1), .. entry]),
            .. Box("stts", new byte[8]), .. Box("stsc", new byte[8]), .. Box("stsz", new byte[12]), .. Box("stco", new byte[8]),
        ]);
        var media = Box("mdia",
        [
            .. Box("mdhd", [.. new byte[12], .. U32(timeScale), .. new byte[4], 0x55, 0xC4, 0, 0]),
            .. Box("hdlr", [.. new byte[8], .. "vide"u8, .. new byte[12], .. "Video\0"u8]),
            .. Box("minf",
            [
                .. Box("vmhd", [0, 0, 0, 1, .. new byte[8]]),
                .. Box("dinf", Box("dref", [.. new byte[4], .. U32(1), .. Box("url ", [0, 0, 0, 1])])),
                .. table,
            ]),
        ]);
        var track = Box("trak",
        [
            .. Box("tkhd", [0, 0, 0, 3, .. new byte[8], .. U32(1), .. new byte[24], .. matrix, .. U32((uint)picture.Width << 16), .. U32((uint)picture.Height << 16)]),
            .. media,
        ]);
        var movie = Box("moov",
        [
            .. Box("mvhd", [.. new byte[12], .. U32(1000), .. new byte[4], .. U32(0x10000), 1, 0, .. new byte[10], .. matrix, .. new byte[24], .. U32(2)]),
            .. track,
            .. Box("mvex", Box("trex", [.. new byte[4], .. U32(1), .. U32(1), .. new byte[12]])),
        ]);
        return [.. Box("ftyp", [.. "iso5"u8, .. U32(512), .. "iso5"u8, .. "iso6"u8, .. "mp41"u8]), .. movie];
    }

    private static byte[] Chunk(byte[][] pictures, IReadOnlyList<(long Time, uint Duration)> times)
    {
        // Per picture: how long it is shown, its size, and whether a decoder can start with it.
        var run = new List<byte>(20 + pictures.Length * 12);
        run.AddRange([0, 0, 0x07, 0x01, .. U32((uint)pictures.Length), .. new byte[4]]);
        for (var i = 0; i < pictures.Length; i++)
            run.AddRange([.. U32(times[i].Duration), .. U32((uint)pictures[i].Length + 4), .. U32(i == 0 ? 0x02000000u : 0x01010000u)]);
        byte[] when = [1, 0, 0, 0, .. new byte[8]];
        BinaryPrimitives.WriteInt64BigEndian(when.AsSpan(4), times[0].Time);
        var fragment = Box("moof",
        [
            .. Box("mfhd", [.. new byte[4], .. U32(1)]),
            .. Box("traf", [.. Box("tfhd", [0, 0x02, 0, 0, .. U32(1)]), .. Box("tfdt", when), .. Box("trun", [.. run])]),
        ]);
        // Where the pictures start, counted from the start of this file. The number sits 12 bytes before the end of the header's first part.
        var offsetAt = fragment.Length - (run.Count - 8);
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(offsetAt), (uint)fragment.Length + 8);

        var size = pictures.Sum(p => p.Length + 4);
        var chunk = new byte[fragment.Length + 8 + size];
        fragment.CopyTo(chunk, 0);
        var at = fragment.Length;
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(at), (uint)size + 8);
        "mdat"u8.CopyTo(chunk.AsSpan(at + 4));
        at += 8;
        foreach (var unit in pictures)
        {
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(at), (uint)unit.Length);
            unit.CopyTo(chunk, at + 4);
            at += 4 + unit.Length;
        }
        return chunk;
    }

    private static byte[] Box(string name, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        for (var i = 0; i < 4; i++)
            box[4 + i] = (byte)name[i];
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] U32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] U16(int value) => [(byte)(value >> 8), (byte)value];
}
