using System.Buffers.Binary;

namespace Neox.Tests.Support;

/// <summary>
/// Writes picture subtitles of the Blu-ray kind (a PGS file, ending .sup), so tests have some without a disc.
/// ffmpeg turns them into the DVD kind where a test needs that.
/// </summary>
public static class PgsFile
{
    private const byte Palette = 0x14, Object = 0x15, Composition = 0x16, Windows = 0x17, End = 0x80;

    /// <summary>One part of a PGS file: when it counts, what it is, and its content.</summary>
    public sealed record PgsSegment(double Time, byte Type, byte[] Content);

    /// <summary>
    /// A file that shows one white box with a black border for each cue. It starts with an empty screen
    /// at time zero, because ffmpeg counts the times of a file from its first entry.
    /// </summary>
    public static byte[] Make(int width, int height, params (double From, double To, int X, int Y, int Width, int Height)[] cues)
    {
        var file = new MemoryStream();
        Screen(file, 0, width, height, null);
        foreach (var cue in cues)
        {
            Screen(file, cue.From, width, height, (cue.X, cue.Y, cue.Width, cue.Height));
            Screen(file, cue.To, width, height, null);
        }
        return file.ToArray();
    }

    /// <summary>The parts of a PGS file, in order.</summary>
    public static List<PgsSegment> Segments(byte[] file)
    {
        var segments = new List<PgsSegment>();
        for (var at = 0; at + 13 <= file.Length;)
        {
            Assert.Equal((byte)'P', file[at]);
            Assert.Equal((byte)'G', file[at + 1]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at + 11));
            segments.Add(new PgsSegment(BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at + 2)) / 90000.0, file[at + 10], file[(at + 13)..(at + 13 + length)]));
            at += 13 + length;
        }
        return segments;
    }

    // Everything that changes the screen at one time: what is shown and where, its colours, and the picture itself.
    private static void Screen(Stream file, double time, int width, int height, (int X, int Y, int Width, int Height)? box)
    {
        var composition = new List<byte>();
        Add16(composition, width, height);
        composition.AddRange([0x10, 0, 0, (byte)(box is null ? 0x00 : 0x80), 0, 0, (byte)(box is null ? 0 : 1)]);
        if (box is { } shown)
        {
            composition.AddRange([0, 0, 0, 0]); // Object 0 in window 0, whole.
            Add16(composition, shown.X, shown.Y);
        }
        Write(file, time, Composition, composition);

        var windows = new List<byte> { (byte)(box is null ? 0 : 1) };
        if (box is { } placed)
        {
            windows.Add(0);
            Add16(windows, placed.X, placed.Y, placed.Width, placed.Height);
        }
        Write(file, time, Windows, windows);

        if (box is { } drawn)
        {
            // Colour 1 is white and colour 2 is black, both solid. Each entry: number, Y, Cr, Cb, alpha.
            Write(file, time, Palette, [0, 0, 1, 235, 128, 128, 255, 2, 16, 128, 128, 255]);

            var lines = new List<byte>();
            for (var y = 0; y < drawn.Height; y++)
            {
                var border = y < 2 || y >= drawn.Height - 2;
                if (border)
                    Run(lines, drawn.Width, 2);
                else
                {
                    Run(lines, 2, 2);
                    Run(lines, drawn.Width - 4, 1);
                    Run(lines, 2, 2);
                }
                lines.AddRange([0, 0]); // The end of the line.
            }
            var picture = new List<byte> { 0, 0, 0, 0xC0 }; // Object 0, version 0, sent in one piece.
            picture.AddRange([(byte)((lines.Count + 4) >> 16), (byte)((lines.Count + 4) >> 8), (byte)(lines.Count + 4)]);
            Add16(picture, drawn.Width, drawn.Height);
            picture.AddRange(lines);
            Write(file, time, Object, picture);
        }
        Write(file, time, End, []);
    }

    // A run of pixels of one colour: short runs as they are, longer ones as a count and the colour.
    private static void Run(List<byte> lines, int count, byte colour)
    {
        if (count < 3)
            lines.AddRange(Enumerable.Repeat(colour, count));
        else if (count < 64)
            lines.AddRange([0, (byte)(0x80 | count), colour]);
        else
            lines.AddRange([0, (byte)(0xC0 | count >> 8), (byte)count, colour]);
    }

    private static void Add16(List<byte> bytes, params int[] values)
    {
        foreach (var value in values)
            bytes.AddRange([(byte)(value >> 8), (byte)value]);
    }

    private static void Write(Stream file, double time, byte type, List<byte> content)
    {
        Span<byte> header = stackalloc byte[13];
        header[0] = (byte)'P';
        header[1] = (byte)'G';
        BinaryPrimitives.WriteUInt32BigEndian(header[2..], (uint)Math.Round(time * 90000));
        header[10] = type;
        BinaryPrimitives.WriteUInt16BigEndian(header[11..], (ushort)content.Count);
        file.Write(header);
        file.Write(content.ToArray());
    }
}
