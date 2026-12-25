using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Neox.Chunker.Core;

/// <summary>
/// One coded picture. Times count in units of the track's time scale.
/// ShowDelay is how much later than its decoding the picture is shown.
/// </summary>
public sealed record CodedSample(long DecodeTime, uint Duration, int ShowDelay, bool Sync, byte[] Data)
{
    public long ShowTime => DecodeTime + ShowDelay;
}

/// <summary>
/// Reads the fragmented MP4 that ffmpeg writes to a pipe for one track: the header first, then the pictures.
/// It reads forward only, so it works on a pipe, and holds no more than one picture at a time.
/// </summary>
public sealed class FragmentReader(Stream input)
{
    private const uint NotSync = 0x10000;

    private long _position;
    private Box? _next;
    private (uint Duration, uint Size, uint Flags) _defaults;

    /// <summary>The init file: everything before the first fragment.</summary>
    public byte[] Header { get; private set; } = [];
    public uint TimeScale { get; private set; }
    public uint TrackId { get; private set; } = 1;

    private readonly record struct Box(string Type, long Start, int HeaderSize, long Size, byte[] RawHeader)
    {
        public long BodySize => Size - HeaderSize;
        public long End => Start + Size;
    }

    public async Task ReadHeaderAsync(CancellationToken ct)
    {
        using var header = new MemoryStream();
        while (await ReadBoxAsync(ct) is { } box)
        {
            if (box.Type == "moof")
            {
                _next = box;
                break;
            }
            var body = await ReadAsync(box.BodySize, ct);
            header.Write(box.RawHeader);
            header.Write(body);
            if (box.Type == "moov")
                ReadMovie(body);
        }
        Header = header.ToArray();
        if (TimeScale == 0)
            throw new InvalidDataException("ffmpeg sent no video.");
    }

    public async IAsyncEnumerable<CodedSample> ReadSamplesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var box = _next ?? await ReadBoxAsync(ct);
        _next = null;
        for (; box is { } current; box = await ReadBoxAsync(ct))
        {
            if (current.Type != "moof")
            {
                await SkipToAsync(current.End, ct);
                continue;
            }
            var runs = ReadFragment(await ReadAsync(current.BodySize, ct));
            if (await ReadBoxAsync(ct) is not { Type: "mdat" } data)
                throw new InvalidDataException("ffmpeg sent a fragment without pictures.");
            foreach (var run in runs)
            {
                if (run.DataOffset is { } offset)
                    await SkipToAsync(current.Start + offset, ct);
                foreach (var sample in run.Samples)
                {
                    if (_position + sample.Size > data.End)
                        throw new InvalidDataException("ffmpeg sent a fragment that is cut short.");
                    yield return new CodedSample(sample.DecodeTime, sample.Duration, sample.ShowDelay, sample.Sync,
                        await ReadAsync(sample.Size, ct));
                }
            }
            await SkipToAsync(data.End, ct);
        }
    }

    private void ReadMovie(byte[] movie)
    {
        if (Find(movie, "trak", "mdia", "mdhd") is { Length: >= 24 } mediaHeader)
            TimeScale = BinaryPrimitives.ReadUInt32BigEndian(mediaHeader.AsSpan(mediaHeader[0] == 1 ? 20 : 12));
        if (Find(movie, "mvex", "trex") is { Length: >= 24 } defaults)
        {
            TrackId = BinaryPrimitives.ReadUInt32BigEndian(defaults.AsSpan(4));
            _defaults = (
                BinaryPrimitives.ReadUInt32BigEndian(defaults.AsSpan(12)),
                BinaryPrimitives.ReadUInt32BigEndian(defaults.AsSpan(16)),
                BinaryPrimitives.ReadUInt32BigEndian(defaults.AsSpan(20)));
        }
    }

    private sealed record Run(int? DataOffset, List<(long DecodeTime, uint Duration, int ShowDelay, bool Sync, uint Size)> Samples);

    private List<Run> ReadFragment(byte[] fragment)
    {
        var runs = new List<Run>();
        foreach (var (type, body) in Boxes(fragment))
        {
            if (type != "traf")
                continue;
            var defaults = _defaults;
            long time = 0;
            foreach (var (name, box) in Boxes(body))
            {
                var data = box.AsSpan();
                var flags = BinaryPrimitives.ReadUInt32BigEndian(data) & 0xFFFFFF;
                var pos = 4;
                uint Next(ReadOnlySpan<byte> from)
                {
                    pos += 4;
                    return BinaryPrimitives.ReadUInt32BigEndian(from[(pos - 4)..]);
                }
                switch (name)
                {
                    case "tfhd":
                        pos += 4; // Track id.
                        if ((flags & 0x1) != 0)
                            throw new InvalidDataException("ffmpeg sent a fragment layout that this app does not read.");
                        if ((flags & 0x2) != 0)
                            pos += 4;
                        if ((flags & 0x8) != 0)
                            defaults.Duration = Next(data);
                        if ((flags & 0x10) != 0)
                            defaults.Size = Next(data);
                        if ((flags & 0x20) != 0)
                            defaults.Flags = Next(data);
                        break;
                    case "tfdt":
                        time = data[0] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(data[4..]) : BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                        break;
                    case "trun":
                        var count = Next(data);
                        int? offset = (flags & 0x1) != 0 ? (int)Next(data) : null;
                        uint? first = (flags & 0x4) != 0 ? Next(data) : null;
                        var run = new Run(offset, new((int)count));
                        for (var i = 0; i < count; i++)
                        {
                            var duration = (flags & 0x100) != 0 ? Next(data) : defaults.Duration;
                            var size = (flags & 0x200) != 0 ? Next(data) : defaults.Size;
                            var sampleFlags = (flags & 0x400) != 0 ? Next(data) : i == 0 && first is { } f ? f : defaults.Flags;
                            var delay = (flags & 0x800) != 0 ? (int)Next(data) : 0;
                            run.Samples.Add((time, duration, delay, (sampleFlags & NotSync) == 0, size));
                            time += duration;
                        }
                        runs.Add(run);
                        break;
                }
            }
        }
        if (runs.Count > 0 && runs[0].DataOffset is null)
            throw new InvalidDataException("ffmpeg sent a fragment layout that this app does not read.");
        return runs;
    }

    private static byte[]? Find(byte[] data, params string[] path)
    {
        foreach (var name in path)
        {
            var found = Boxes(data).FirstOrDefault(b => b.Type == name).Body;
            if (found is null)
                return null;
            data = found;
        }
        return data;
    }

    private static IEnumerable<(string Type, byte[] Body)> Boxes(byte[] data)
    {
        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            var header = 8;
            if (size == 1 && pos + 16 <= data.Length)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - pos;
            }
            if (size < header || pos + size > data.Length)
                yield break;
            yield return (Encoding.ASCII.GetString(data, pos + 4, 4), data[(pos + header)..(int)(pos + size)]);
            pos += (int)size;
        }
    }

    private async Task<Box?> ReadBoxAsync(CancellationToken ct)
    {
        var start = _position;
        var header = new byte[16];
        var read = await input.ReadAtLeastAsync(header.AsMemory(0, 8), 8, false, ct);
        _position += read;
        if (read == 0)
            return null;
        if (read < 8)
            throw new EndOfStreamException("ffmpeg stopped in the middle of the video.");
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var headerSize = 8;
        if (size == 1)
        {
            await input.ReadExactlyAsync(header.AsMemory(8, 8), ct);
            _position += 8;
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
            headerSize = 16;
        }
        if (size < headerSize)
            throw new InvalidDataException("ffmpeg sent video that this app can't read.");
        return new Box(Encoding.ASCII.GetString(header, 4, 4), start, headerSize, size, header[..headerSize]);
    }

    private async Task<byte[]> ReadAsync(long count, CancellationToken ct)
    {
        if (count > int.MaxValue - 64)
            throw new InvalidDataException("ffmpeg sent video that this app can't read.");
        var data = new byte[count];
        try
        {
            await input.ReadExactlyAsync(data, ct);
        }
        catch (EndOfStreamException)
        {
            throw new EndOfStreamException("ffmpeg stopped in the middle of the video.");
        }
        _position += count;
        return data;
    }

    private async Task SkipToAsync(long position, CancellationToken ct)
    {
        if (position < _position)
            throw new InvalidDataException("ffmpeg sent a fragment layout that this app does not read.");
        var buffer = new byte[Math.Min(position - _position, 64 * 1024)];
        while (_position < position)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, position - _position)), ct);
            if (read == 0)
                throw new EndOfStreamException("ffmpeg stopped in the middle of the video.");
            _position += read;
        }
    }
}

/// <summary>Writes pictures as one fMP4 fragment, which is what a chunk file is.</summary>
public static class FragmentWriter
{
    private const uint SyncFlags = 0x02000000;      // Depends on no other picture.
    private const uint DependentFlags = 0x01010000; // Depends on others, and is no key frame.

    public static void Write(Stream output, uint sequence, uint trackId, IReadOnlyList<CodedSample> samples)
    {
        if (samples.Count == 0)
            throw new ArgumentException("A chunk needs at least one picture.", nameof(samples));
        var dataSize = samples.Sum(s => (long)s.Data.Length);
        var large = dataSize + 8 > uint.MaxValue;
        var runSize = 20 + 16 * samples.Count;
        var trackSize = 8 + 16 + 20 + runSize;
        var size = 8 + 16 + trackSize;
        var buffer = new byte[size + (large ? 16 : 8)];
        var pos = 0;

        void Number(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(pos), value);
            pos += 4;
        }
        void Start(int boxSize, string type)
        {
            Number((uint)boxSize);
            Encoding.ASCII.GetBytes(type, buffer.AsSpan(pos));
            pos += 4;
        }

        Start(size, "moof");
        Start(16, "mfhd");
        Number(0);
        Number(sequence);
        Start(trackSize, "traf");
        Start(16, "tfhd");
        Number(0x020000); // Offsets count from the start of this fragment.
        Number(trackId);
        Start(20, "tfdt");
        Number(0x01000000); // Version 1: a 64 bit time.
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(pos), (ulong)samples[0].DecodeTime);
        pos += 8;
        Start(runSize, "trun");
        Number(0x01000F01); // Version 1, with offset, duration, size, flags and show delay for every picture.
        Number((uint)samples.Count);
        Number((uint)buffer.Length);
        foreach (var sample in samples)
        {
            Number(sample.Duration);
            Number((uint)sample.Data.Length);
            Number(sample.Sync ? SyncFlags : DependentFlags);
            Number((uint)sample.ShowDelay);
        }
        if (large)
        {
            Start(1, "mdat");
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(pos), (ulong)dataSize + 16);
        }
        else
        {
            Start((int)(dataSize + 8), "mdat");
        }
        output.Write(buffer);
        foreach (var sample in samples)
            output.Write(sample.Data);
    }
}
