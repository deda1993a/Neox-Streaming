using System.Buffers;
using System.Buffers.Binary;

namespace Neox.Server.Streaming;

/// <summary>
/// Turns the pictures or sound frames of one track, as they are stored in the chunks, into the form
/// a transport stream carries them in. The coded data itself is copied, never decoded or encoded again.
/// </summary>
public abstract class ElementaryStream
{
    /// <summary>How the programme map names the coding.</summary>
    public abstract byte StreamType { get; }

    /// <summary>The stream id in the packet headers.</summary>
    public abstract byte StreamId { get; }

    /// <summary>Extra lines for the programme map, which some players need to recognise the coding.</summary>
    public virtual byte[] Descriptors => [];

    /// <summary>A number per coding. It goes into the packet id, so a programme with another coding gets other ids.</summary>
    public abstract int Kind { get; }

    public virtual bool IsVideo => false;

    /// <summary>VC-1 is told apart by an extension of the stream id.</summary>
    public virtual byte? StreamIdExtension => null;

    /// <summary>False for pictures that no other picture needs. Only asked where the chunks have no show times.</summary>
    public virtual bool IsReference(ReadOnlySpan<byte> data) => true;

    public abstract void Write(ArrayBufferWriter<byte> output, Sample sample);

    /// <summary>Null when a transport stream can't carry the coding.</summary>
    public static ElementaryStream? Create(string codecName, TrackSetup setup) => codecName switch
    {
        "h264" => NalStream.H264(setup),
        "hevc" => NalStream.Hevc(setup),
        "mpeg1video" or "mpeg2video" => new MpegVideoStream(codecName == "mpeg1video", setup),
        "vc1" => new Vc1Stream(setup),
        "aac" => AdtsStream.Create(setup),
        "ac3" => new FramedAudioStream(0x81, 0xBD, 5, [0x05, 0x04, .. "AC-3"u8, 0x6A, 0x01, 0x00]),
        "eac3" => new FramedAudioStream(0x87, 0xBD, 6, [0x05, 0x04, .. "EAC3"u8, 0x7A, 0x01, 0x00]),
        "dts" => new FramedAudioStream(0x82, 0xBD, 7, [0x05, 0x04, .. "DTS1"u8]),
        "mp2" or "mp3" => new FramedAudioStream((byte)(setup.TimeScale < 32000 ? 0x04 : 0x03), 0xC0, codecName == "mp2" ? 8 : 9, []),
        _ => null,
    };

    /// <summary>Reads the settings of MPEG codings: what the coding is, and the bytes its decoder starts with.</summary>
    protected static (byte ObjectType, ReadOnlyMemory<byte> Specific) ReadEsds(ReadOnlyMemory<byte> box)
    {
        var data = box.Span;
        var pos = 4;
        if (!Tag(data, ref pos, 0x03, out _) || pos + 3 > data.Length)
            return default;
        var flags = data[pos + 2];
        pos += 3;
        if ((flags & 0x80) != 0)
            pos += 2;
        if ((flags & 0x40) != 0 && pos < data.Length)
            pos += 1 + data[pos];
        if ((flags & 0x20) != 0)
            pos += 2;
        if (!Tag(data, ref pos, 0x04, out _) || pos + 13 > data.Length)
            return default;
        var type = data[pos];
        pos += 13;
        return Tag(data, ref pos, 0x05, out var length) && pos + length <= data.Length ? (type, box.Slice(pos, length)) : (type, default);

        static bool Tag(ReadOnlySpan<byte> data, ref int pos, byte tag, out int length)
        {
            length = 0;
            if (pos >= data.Length || data[pos++] != tag)
                return false;
            for (var i = 0; i < 4 && pos < data.Length; i++)
            {
                var b = data[pos++];
                length = (length << 7) | (b & 0x7F);
                if ((b & 0x80) == 0)
                    return true;
            }
            return false;
        }
    }

    /// <summary>Finds 00 00 01 and returns the position of the byte after it, or -1.</summary>
    protected static int StartCode(ReadOnlySpan<byte> data, int from)
    {
        if (from >= data.Length)
            return -1;
        var found = data[from..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return found < 0 || from + found + 3 >= data.Length ? -1 : from + found + 3;
    }
}

/// <summary>H.264 and HEVC: the chunks hold each unit behind its length, a transport stream wants start codes.</summary>
public sealed class NalStream : ElementaryStream
{
    private static readonly byte[] Start = [0, 0, 0, 1];
    private readonly bool _hevc;
    private readonly int _lengthSize;
    private readonly byte[] _parameterSets;

    private NalStream(bool hevc, int lengthSize, byte[] parameterSets) =>
        (_hevc, _lengthSize, _parameterSets) = (hevc, lengthSize, parameterSets);

    public override byte StreamType => (byte)(_hevc ? 0x24 : 0x1B);
    public override byte StreamId => 0xE0;
    public override byte[] Descriptors => _hevc ? [0x05, 0x04, .. "HEVC"u8] : [];
    public override int Kind => _hevc ? 1 : 0;
    public override bool IsVideo => true;

    public static NalStream? H264(TrackSetup setup)
    {
        var box = setup.Settings("avcC").Span;
        if (box.Length < 7)
            return null;
        var sets = new ArrayBufferWriter<byte>();
        var pos = 5;
        for (var kind = 0; kind < 2 && pos < box.Length; kind++)
        {
            var count = kind == 0 ? box[pos++] & 0x1F : box[pos++];
            for (var i = 0; i < count && pos + 2 <= box.Length; i++)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(box[pos..]);
                pos += 2;
                if (pos + length > box.Length)
                    return null;
                sets.Write(Start);
                sets.Write(box.Slice(pos, length));
                pos += length;
            }
        }
        return new NalStream(false, (box[4] & 3) + 1, sets.WrittenSpan.ToArray());
    }

    public static NalStream? Hevc(TrackSetup setup)
    {
        var box = setup.Settings("hvcC").Span;
        if (box.Length < 23)
            return null;
        var sets = new ArrayBufferWriter<byte>();
        var pos = 23;
        for (var array = 0; array < box[22] && pos + 3 <= box.Length; array++)
        {
            var count = BinaryPrimitives.ReadUInt16BigEndian(box[(pos + 1)..]);
            pos += 3;
            for (var i = 0; i < count && pos + 2 <= box.Length; i++)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(box[pos..]);
                pos += 2;
                if (pos + length > box.Length)
                    return null;
                sets.Write(Start);
                sets.Write(box.Slice(pos, length));
                pos += length;
            }
        }
        return new NalStream(true, (box[21] & 3) + 1, sets.WrittenSpan.ToArray());
    }

    public override void Write(ArrayBufferWriter<byte> output, Sample sample)
    {
        var data = sample.Data.Span;
        var pos = 0;
        var first = true;
        while (pos + _lengthSize <= data.Length)
        {
            var length = 0;
            for (var i = 0; i < _lengthSize; i++)
                length = (length << 8) | data[pos + i];
            pos += _lengthSize;
            if (length <= 0 || length > data.Length - pos)
                break;
            var unit = data.Slice(pos, length);
            pos += length;
            var isDelimiter = _hevc ? ((unit[0] >> 1) & 0x3F) == 35 : (unit[0] & 0x1F) == 9;
            if (first)
            {
                // Every picture starts with a delimiter, and a key frame carries the settings a decoder needs to start there.
                output.Write(Start);
                output.Write(isDelimiter ? unit : _hevc ? [0x46, 0x01, 0x50] : (ReadOnlySpan<byte>)[0x09, 0xF0]);
                if (sample.Sync)
                    output.Write(_parameterSets);
                first = false;
                if (isDelimiter)
                    continue;
            }
            output.Write(Start);
            output.Write(unit);
        }
    }
}

/// <summary>MPEG-1 and MPEG-2 video, as on DVDs. The pictures already are in the form a transport stream wants.</summary>
public sealed class MpegVideoStream(bool mpeg1, TrackSetup setup) : ElementaryStream
{
    private readonly ReadOnlyMemory<byte> _sequenceHeader = ReadEsds(setup.Settings("esds")).Specific;

    public override byte StreamType => (byte)(mpeg1 ? 0x01 : 0x02);
    public override byte StreamId => 0xE0;
    public override int Kind => mpeg1 ? 4 : 2;
    public override bool IsVideo => true;

    public override bool IsReference(ReadOnlySpan<byte> data)
    {
        for (var pos = 0; (pos = StartCode(data, pos)) >= 0;)
        {
            if (data[pos] == 0x00)
                return pos + 2 >= data.Length || ((data[pos + 2] >> 3) & 7) != 3; // 3 is a B picture.
        }
        return true;
    }

    public override void Write(ArrayBufferWriter<byte> output, Sample sample)
    {
        var data = sample.Data.Span;
        // A decoder can only start at a key frame that has the sequence header in front of it.
        if (sample.Sync && !_sequenceHeader.IsEmpty && StartCode(data, 0) is var pos && (pos < 0 || data[pos] != 0xB3))
            output.Write(_sequenceHeader.Span);
        output.Write(data);
    }
}

/// <summary>VC-1, advanced profile, as on Blu-ray discs.</summary>
public sealed class Vc1Stream : ElementaryStream
{
    private const byte SequenceHeader = 0x0F, EntryPoint = 0x0E, Frame = 0x0D;
    private readonly byte[] _sequence = [];
    private readonly byte[] _entry = [];
    private readonly bool _interlace;

    public Vc1Stream(TrackSetup setup)
    {
        // The settings box holds the sequence header and the entry point header, each behind a start code.
        var box = setup.Settings("dvc1").Span;
        var start = StartCode(box, 0);
        if (start < 0 || box[start] != SequenceHeader)
            return;
        var headers = box[(start - 3)..];
        var entry = StartCode(headers, 4);
        while (entry >= 0 && headers[entry] != EntryPoint)
            entry = StartCode(headers, entry);
        _sequence = (entry < 0 ? headers : headers[..(entry - 3)]).ToArray();
        _entry = entry < 0 ? [] : headers[(entry - 3)..].ToArray();
        _interlace = _sequence.Length > 9 && (_sequence[9] & 0x40) != 0;
    }

    public override byte StreamType => 0xEA;
    public override byte StreamId => 0xFD;
    public override byte? StreamIdExtension => 0x55;
    public override byte[] Descriptors => [0x05, 0x04, .. "VC-1"u8];
    public override int Kind => 3;
    public override bool IsVideo => true;

    public override bool IsReference(ReadOnlySpan<byte> data)
    {
        var payload = data;
        if (HasStartCode(data))
        {
            var pos = StartCode(data, 0);
            while (pos >= 0 && data[pos] != Frame)
                pos = StartCode(data, pos);
            if (pos < 0 || pos + 1 >= data.Length)
                return true;
            payload = data[(pos + 1)..];
        }
        if (payload.IsEmpty)
            return true;
        int bits = payload[0], at = 7;
        bool Bit() => ((bits >> at--) & 1) != 0;
        if (_interlace && Bit() && Bit())
            return ((bits >> 3) & 7) < 4; // Two fields: the types from 4 on are B fields.
        // P is 0, B is 10, I is 110, an intra B is 1110 and a skipped picture is 1111.
        return !Bit() || (Bit() && (!Bit() || Bit()));
    }

    public override void Write(ArrayBufferWriter<byte> output, Sample sample)
    {
        var data = sample.Data.Span;
        var first = HasStartCode(data) ? data[3] : (byte?)null;
        if (sample.Sync && first != SequenceHeader)
        {
            output.Write(_sequence);
            if (first != EntryPoint)
                output.Write(_entry);
        }
        if (first is null)
            output.Write((ReadOnlySpan<byte>)[0, 0, 1, Frame]);
        output.Write(data);
    }

    private static bool HasStartCode(ReadOnlySpan<byte> data) => data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1;
}

/// <summary>AAC: every frame gets the short ADTS header that says how to decode it.</summary>
public sealed class AdtsStream : ElementaryStream
{
    private static readonly int[] Rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
    private readonly int _profile, _rate, _channels;

    private AdtsStream(int profile, int rate, int channels) => (_profile, _rate, _channels) = (profile, rate, channels);

    public override byte StreamType => 0x0F;
    public override byte StreamId => 0xC0;
    public override int Kind => 10;

    public static AdtsStream? Create(TrackSetup setup)
    {
        var settings = ReadEsds(setup.Settings("esds")).Specific.Span;
        if (settings.Length < 2)
            return null;
        var bit = 0;
        var objectType = Read(settings, ref bit, 5);
        if (objectType == 31)
            objectType = 32 + Read(settings, ref bit, 6);
        var rate = Read(settings, ref bit, 4);
        if (rate == 15)
            rate = Array.IndexOf(Rates, Read(settings, ref bit, 24));
        var channels = Read(settings, ref bit, 4);
        if (objectType is 5 or 29)
        {
            // Spectral band replication on top of plain AAC. Players find it in the frames themselves.
            if (Read(settings, ref bit, 4) == 15)
                bit += 24;
            objectType = Read(settings, ref bit, 5);
        }
        // The header has no room for other kinds of AAC, or for a channel layout that is written out in full.
        return objectType is < 1 or > 4 || rate is < 0 or > 12 || channels is < 1 or > 7 ? null : new AdtsStream(objectType - 1, rate, channels);
    }

    public override void Write(ArrayBufferWriter<byte> output, Sample sample)
    {
        var length = sample.Data.Length + 7;
        Span<byte> header =
        [
            0xFF, 0xF1,
            (byte)((_profile << 6) | (_rate << 2) | (_channels >> 2)),
            (byte)(((_channels & 3) << 6) | (length >> 11)),
            (byte)(length >> 3),
            (byte)(((length & 7) << 5) | 0x1F),
            0xFC,
        ];
        output.Write(header);
        output.Write(sample.Data.Span);
    }

    private static int Read(ReadOnlySpan<byte> data, ref int bit, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++, bit++)
            value = (value << 1) | (bit / 8 < data.Length ? (data[bit / 8] >> (7 - bit % 8)) & 1 : 0);
        return value;
    }
}

/// <summary>Sound whose frames already are what a transport stream carries: AC-3, E-AC-3, DTS, MP2 and MP3.</summary>
public sealed class FramedAudioStream(byte streamType, byte streamId, int kind, byte[] descriptors) : ElementaryStream
{
    public override byte StreamType => streamType;
    public override byte StreamId => streamId;
    public override byte[] Descriptors => descriptors;
    public override int Kind => kind;

    public override void Write(ArrayBufferWriter<byte> output, Sample sample) => output.Write(sample.Data.Span);
}
