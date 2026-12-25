using System.Buffers.Binary;
using System.Text;

namespace Neox.Server.Streaming;

/// <summary>One coded picture or sound frame of a chunk. Times count in units of the track's time scale.</summary>
public readonly record struct Sample(long DecodeTime, long ShowTime, uint Duration, bool Sync, ReadOnlyMemory<byte> Data);

/// <summary>Reads the boxes that MP4 files are made of.</summary>
public static class Mp4
{
    public static IEnumerable<(string Type, int Start, ReadOnlyMemory<byte> Body)> Boxes(ReadOnlyMemory<byte> data)
    {
        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.Span[pos..]);
            var header = 8;
            if (size == 1 && pos + 16 <= data.Length)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Span[(pos + 8)..]);
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - pos;
            }
            if (size < header || size > data.Length - pos)
                yield break;
            yield return (Encoding.ASCII.GetString(data.Span.Slice(pos + 4, 4)), pos, data.Slice(pos + header, (int)size - header));
            pos += (int)size;
        }
    }

    public static ReadOnlyMemory<byte>? Find(ReadOnlyMemory<byte> data, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
        {
            ReadOnlyMemory<byte>? found = null;
            foreach (var box in Boxes(data))
            {
                if (box.Type == name)
                {
                    found = box.Body;
                    break;
                }
            }
            if (found is null)
                return null;
            data = found.Value;
        }
        return data;
    }
}

/// <summary>What the init file of a track says: its time scale, its coding and the settings a decoder needs.</summary>
public sealed class TrackSetup
{
    private const uint NotSync = 0x10000;
    private readonly Dictionary<string, ReadOnlyMemory<byte>> _settings = [];
    private (uint Duration, uint Size, uint Flags) _defaults;

    public uint TimeScale { get; private set; }

    /// <summary>The four letter name of the coding, such as avc1 or mp4a.</summary>
    public string Format { get; private set; } = "";

    /// <summary>A settings box of the coding, such as avcC, hvcC, esds or dvc1. Empty when there is none.</summary>
    public ReadOnlyMemory<byte> Settings(string box) => _settings.GetValueOrDefault(box);

    public static TrackSetup Parse(ReadOnlyMemory<byte> init)
    {
        var setup = new TrackSetup();
        if (Mp4.Find(init, "moov") is not { } movie)
            throw new InvalidDataException("The init file of the track has no header.");
        if (Mp4.Find(movie, "trak", "mdia", "mdhd") is { Length: >= 24 } header)
            setup.TimeScale = BinaryPrimitives.ReadUInt32BigEndian(header.Span[(header.Span[0] == 1 ? 20 : 12)..]);
        if (setup.TimeScale == 0)
            throw new InvalidDataException("The init file of the track has no time scale.");
        if (Mp4.Find(movie, "mvex", "trex") is { Length: >= 24 } defaults)
        {
            setup._defaults = (
                BinaryPrimitives.ReadUInt32BigEndian(defaults.Span[12..]),
                BinaryPrimitives.ReadUInt32BigEndian(defaults.Span[16..]),
                BinaryPrimitives.ReadUInt32BigEndian(defaults.Span[20..]));
        }

        var isVideo = Mp4.Find(movie, "trak", "mdia", "hdlr") is { Length: >= 12 } handler && handler.Span.Slice(8, 4).SequenceEqual("vide"u8);
        if (Mp4.Find(movie, "trak", "mdia", "minf", "stbl", "stsd") is { Length: > 8 } description)
        {
            foreach (var entry in Mp4.Boxes(description[8..]))
            {
                setup.Format = entry.Type;
                // The settings boxes come after a fixed part, which is longer for pictures than for sound.
                var skip = isVideo ? 78 : 28;
                if (!isVideo && entry.Body.Length > 10)
                {
                    skip += BinaryPrimitives.ReadUInt16BigEndian(entry.Body.Span[8..]) switch { 1 => 16, 2 => 36, _ => 0 };
                }
                if (entry.Body.Length > skip)
                {
                    foreach (var child in Mp4.Boxes(entry.Body[skip..]))
                        setup._settings.TryAdd(child.Type, child.Body);
                }
                break;
            }
        }
        return setup;
    }

    /// <summary>The pictures or sound frames of one chunk file, in the order they are decoded.</summary>
    public List<Sample> ReadSamples(ReadOnlyMemory<byte> chunk)
    {
        var samples = new List<Sample>();
        foreach (var fragment in Mp4.Boxes(chunk))
        {
            if (fragment.Type != "moof")
                continue;
            foreach (var track in Mp4.Boxes(fragment.Body))
            {
                if (track.Type == "traf")
                    ReadTrack(chunk, fragment.Start, track.Body, samples);
            }
        }
        return samples;
    }

    private void ReadTrack(ReadOnlyMemory<byte> chunk, int fragmentStart, ReadOnlyMemory<byte> track, List<Sample> samples)
    {
        var defaults = _defaults;
        long time = 0;
        long dataBase = fragmentStart;
        long next = -1;
        foreach (var (name, _, box) in Mp4.Boxes(track))
        {
            var data = box.Span;
            if (data.Length < 4)
                continue;
            var flags = BinaryPrimitives.ReadUInt32BigEndian(data) & 0xFFFFFF;
            var pos = 4;
            switch (name)
            {
                case "tfhd":
                    pos += 4; // Track id.
                    if ((flags & 0x1) != 0)
                    {
                        dataBase = (long)BinaryPrimitives.ReadUInt64BigEndian(data[pos..]);
                        pos += 8;
                    }
                    if ((flags & 0x2) != 0)
                        pos += 4;
                    if ((flags & 0x8) != 0)
                        defaults.Duration = Next(data, ref pos);
                    if ((flags & 0x10) != 0)
                        defaults.Size = Next(data, ref pos);
                    if ((flags & 0x20) != 0)
                        defaults.Flags = Next(data, ref pos);
                    break;
                case "tfdt":
                    time = data[0] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(data[4..]) : BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                    break;
                case "trun":
                    var signedDelay = data[0] != 0;
                    var count = Next(data, ref pos);
                    var offset = (flags & 0x1) != 0 ? dataBase + (int)Next(data, ref pos) : next >= 0 ? next : dataBase;
                    uint? first = (flags & 0x4) != 0 ? Next(data, ref pos) : null;
                    for (var i = 0; i < count; i++)
                    {
                        var duration = (flags & 0x100) != 0 ? Next(data, ref pos) : defaults.Duration;
                        var size = (flags & 0x200) != 0 ? Next(data, ref pos) : defaults.Size;
                        var sampleFlags = (flags & 0x400) != 0 ? Next(data, ref pos) : i == 0 && first is { } f ? f : defaults.Flags;
                        var raw = (flags & 0x800) != 0 ? Next(data, ref pos) : 0;
                        long delay = signedDelay ? (int)raw : raw;
                        if (offset < 0 || offset + size > chunk.Length)
                            throw new InvalidDataException("A chunk is cut short.");
                        samples.Add(new Sample(time, time + delay, duration, (sampleFlags & NotSync) == 0, chunk.Slice((int)offset, (int)size)));
                        time += duration;
                        offset += size;
                    }
                    next = offset;
                    break;
            }
        }
    }

    private static uint Next(ReadOnlySpan<byte> data, ref int pos)
    {
        pos += 4;
        return BinaryPrimitives.ReadUInt32BigEndian(data[(pos - 4)..]);
    }
}
