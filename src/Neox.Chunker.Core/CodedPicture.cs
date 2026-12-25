namespace Neox.Chunker.Core;

/// <summary>
/// Tells from the coded data itself whether decoding can start at a picture.
/// Container files often get this wrong for VC-1 and MPEG-2, and a chunk must start with such a picture.
/// </summary>
public static class CodedPicture
{
    /// <summary>True or false when the data says so. Null when it doesn't, and the container has to be believed.</summary>
    public static bool? IsKey(string codec, ReadOnlySpan<byte> data) => codec switch
    {
        "vc1" => Vc1(data),
        "mpeg1video" or "mpeg2video" => Mpeg(data),
        _ => null,
    };

    // VC-1, advanced profile: decoding can start where an entry point header comes before the picture.
    private static bool? Vc1(ReadOnlySpan<byte> data)
    {
        const byte EntryPoint = 0x0E, Frame = 0x0D, Field = 0x0C, Slice = 0x0B;
        if (data.Length < 4 || data[0] != 0 || data[1] != 0 || data[2] != 1)
            return null; // No start codes: the headers are only in the container.
        for (var pos = 0; (pos = NextStartCode(data, pos)) >= 0; pos += 4)
        {
            switch (data[pos + 3])
            {
                case EntryPoint:
                    return true;
                case Frame or Field or Slice:
                    return false;
            }
        }
        return false;
    }

    // MPEG-1 and MPEG-2: decoding can start at an I picture. The type is in the header of the picture.
    private static bool? Mpeg(ReadOnlySpan<byte> data)
    {
        for (var pos = 0; (pos = NextStartCode(data, pos)) >= 0; pos += 4)
        {
            if (data[pos + 3] == 0x00)
                return pos + 5 < data.Length ? ((data[pos + 5] >> 3) & 7) == 1 : null;
        }
        return null;
    }

    /// <summary>Finds 00 00 01 followed by one more byte. Returns -1 when there is none.</summary>
    private static int NextStartCode(ReadOnlySpan<byte> data, int from)
    {
        if (from >= data.Length)
            return -1;
        var found = data[from..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return found < 0 || from + found + 3 >= data.Length ? -1 : from + found;
    }
}
