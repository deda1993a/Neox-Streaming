using System.Buffers.Binary;
using System.Text;

namespace Neox.Chunker.Core;

/// <summary>Reads the RFC 6381 codec string out of an fMP4 init file.</summary>
public static class CodecString
{
    public static string FromInitFile(string path) => Read(File.ReadAllBytes(path));

    public static string Read(ReadOnlySpan<byte> init)
    {
        var stsd = init;
        foreach (var name in (string[])["moov", "trak", "mdia", "minf", "stbl", "stsd"])
            stsd = Find(stsd, name) is { IsEmpty: false } box ? box : throw new InvalidDataException($"The init file has no {name} box.");

        var entry = stsd[8..];
        var type = Encoding.ASCII.GetString(entry[4..8]);
        var video = entry.Length > 86 ? entry[86..] : default; // Boxes that follow the visual sample entry.
        var audio = entry.Length > 36 ? entry[36..] : default; // Boxes that follow the audio sample entry.
        return type switch
        {
            "avc1" or "avc3" => Avc(type, Find(video, "avcC")),
            "hvc1" or "hev1" or "dvh1" or "dvhe" => Hevc(type.StartsWith("dv") ? "hvc1" : type, Find(video, "hvcC")),
            "av01" => Av1(Find(video, "av1C")),
            "vp09" => Vp9(Find(video, "vpcC")),
            "mp4v" => $"mp4v.{ObjectType(Find(video, "esds")):X2}",
            "mp4a" => Mp4Audio(Find(audio, "esds")),
            "Opus" => "opus",
            "fLaC" => "flac",
            _ => type,
        };
    }

    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, string name)
    {
        while (data.Length >= 8)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
            if (size < 8 || size > data.Length)
                break;
            if (Encoding.ASCII.GetString(data[4..8]) == name)
                return data[8..size];
            data = data[size..];
        }
        return default;
    }

    private static string Avc(string type, ReadOnlySpan<byte> c) => $"{type}.{c[1]:X2}{c[2]:X2}{c[3]:X2}";

    private static string Hevc(string type, ReadOnlySpan<byte> c)
    {
        var space = (c[1] >> 6) switch { 1 => "A", 2 => "B", 3 => "C", _ => "" };
        var tier = (c[1] & 0x20) != 0 ? 'H' : 'L';
        var flags = BinaryPrimitives.ReadUInt32BigEndian(c[2..]);
        uint reversed = 0;
        for (var i = 0; i < 32; i++)
            reversed |= ((flags >> i) & 1) << (31 - i);
        var text = $"{type}.{space}{c[1] & 0x1F}.{reversed:X}.{tier}{c[12]}";
        var constraints = c[6..12].TrimEnd((byte)0);
        foreach (var b in constraints)
            text += $".{b:X}";
        return text;
    }

    private static string Av1(ReadOnlySpan<byte> c)
    {
        var tier = (c[2] & 0x80) != 0 ? 'H' : 'M';
        var depth = (c[2] & 0x40) == 0 ? 8 : (c[2] & 0x20) == 0 ? 10 : 12;
        return $"av01.{c[1] >> 5}.{c[1] & 0x1F:D2}{tier}.{depth:D2}";
    }

    private static string Vp9(ReadOnlySpan<byte> c) => $"vp09.{c[4]:D2}.{c[5]:D2}.{c[6] >> 4:D2}";

    /// <summary>The MPEG-4 object type, which names the codec: 0x61 is MPEG-2 video, for example.</summary>
    private static int ObjectType(ReadOnlySpan<byte> esds)
    {
        var name = Mp4Audio(esds);
        return name.Length >= 7 ? Convert.ToInt32(name[5..7], 16) : 0;
    }

    private static string Mp4Audio(ReadOnlySpan<byte> esds)
    {
        var data = esds[4..];
        string? objectType = null;
        while (data.Length > 2)
        {
            var tag = data[0];
            var pos = 1;
            while (pos < data.Length - 1 && (data[pos] & 0x80) != 0)
                pos++;
            data = data[(pos + 1)..];
            switch (tag)
            {
                case 3: // ES descriptor: id and flags, then nested descriptors.
                    data = data[3..];
                    break;
                case 4: // Decoder config.
                    objectType = $"mp4a.{data[0]:X2}";
                    if (data[0] != 0x40)
                        return objectType;
                    data = data[13..];
                    break;
                case 5: // AudioSpecificConfig starts with the audio object type.
                    var type = data[0] >> 3;
                    if (type == 31)
                        type = 32 + ((data[0] & 7) << 3 | data[1] >> 5);
                    return $"{objectType}.{type}";
                default:
                    return objectType ?? "mp4a";
            }
        }
        return objectType ?? "mp4a";
    }
}
