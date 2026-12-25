using System.Buffers;
using System.Buffers.Binary;

namespace Neox.Server.Streaming;

/// <summary>One track of a transport stream.</summary>
public sealed class TsTrack(ElementaryStream stream, int pid, string? language)
{
    public ElementaryStream Stream { get; } = stream;
    public int Pid { get; } = pid;

    /// <summary>Three letters, as players show it in their list of sound tracks.</summary>
    public string? Language { get; } = language is { Length: 3 } && language.All(char.IsAsciiLetter) ? language.ToLowerInvariant() : null;
    internal int Packets;
}

/// <summary>
/// Writes an MPEG transport stream: packets of 188 bytes that carry the tables which name the tracks,
/// and the pictures and sound frames with their times. Times count in 90,000ths of a second.
/// </summary>
/// <remarks>
/// Every piece that is written this way starts and ends each packet counter on a full round of 16.
/// Pieces therefore join up without a break in the counters, whichever piece comes next.
/// </remarks>
public sealed class TsWriter
{
    public const int PacketSize = 188;
    private const int MapPid = 0x1000;
    private const int TablesPerPiece = 16;
    private const long TimeMask = (1L << 33) - 1;

    private readonly IBufferWriter<byte> _output;
    private readonly IReadOnlyList<TsTrack> _tracks;
    private readonly byte[] _association;
    private readonly byte[] _map;
    private int _tables;

    /// <param name="mapVersion">Changes when the tracks differ from those of the piece sent before, so that players read the map again.</param>
    public TsWriter(IBufferWriter<byte> output, IReadOnlyList<TsTrack> tracks, int mapVersion = 0)
    {
        (_output, _tracks) = (output, tracks);
        _association = Section([0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xE0 | (MapPid >> 8), MapPid & 0xFF]);

        var clock = tracks.FirstOrDefault(t => t.Stream.IsVideo) ?? tracks[0];
        var entries = new ArrayBufferWriter<byte>();
        foreach (var track in tracks)
        {
            byte[] details = track.Language is { } language
                ? [.. track.Stream.Descriptors, 0x0A, 0x04, (byte)language[0], (byte)language[1], (byte)language[2], 0x00]
                : track.Stream.Descriptors;
            entries.Write([track.Stream.StreamType, (byte)(0xE0 | (track.Pid >> 8)), (byte)track.Pid, (byte)(0xF0 | (details.Length >> 8)), (byte)details.Length]);
            entries.Write(details);
        }
        var length = 9 + entries.WrittenCount + 4;
        _map = Section([
            0x02, (byte)(0xB0 | (length >> 8)), (byte)length, 0x00, 0x01, (byte)(0xC1 | ((mapVersion & 0x1F) << 1)), 0x00, 0x00,
            (byte)(0xE0 | (clock.Pid >> 8)), (byte)clock.Pid, 0xF0, 0x00, .. entries.WrittenSpan]);
        ClockPid = clock.Pid;
    }

    public int ClockPid { get; }
    public long BytesWritten { get; private set; }

    /// <summary>The tables that tell a player which tracks there are. A piece carries them 16 times.</summary>
    public void WriteTables()
    {
        if (_tables == TablesPerPiece)
            return;
        WriteSection(0, _association);
        WriteSection(MapPid, _map);
        _tables++;
    }

    /// <summary>Writes one picture, or a few sound frames, with its times.</summary>
    /// <param name="decodeTime">Null when it is the same as the show time.</param>
    /// <param name="clock">The clock reference to send along. Only on the track that carries the clock.</param>
    /// <param name="last">True for the last call of this track in the piece.</param>
    /// <param name="jump">True where the times don't follow on from what was sent before on this track, as at a change of programme.</param>
    public void WritePes(TsTrack track, ReadOnlySpan<byte> payload, long showTime, long? decodeTime, bool keyFrame, long? clock, bool last, bool jump = false)
    {
        var stream = track.Stream;
        Span<byte> header = stackalloc byte[22];
        var both = decodeTime is { } d && d != showTime;
        var headerData = 5 + (both ? 5 : 0) + (stream.StreamIdExtension is null ? 0 : 3);
        // Only a picture may leave its length open, which it must when it is too long for the field.
        var packetLength = 3 + headerData + payload.Length;
        if (packetLength > 0xFFFF)
            packetLength = 0;
        header[0] = 0;
        header[1] = 0;
        header[2] = 1;
        header[3] = stream.StreamId;
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)packetLength);
        header[6] = 0x84; // The data starts at the start of a frame.
        header[7] = (byte)((both ? 0xC0 : 0x80) | (stream.StreamIdExtension is null ? 0 : 0x01));
        header[8] = (byte)headerData;
        var size = 9;
        WriteTime(header[size..], both ? 0x3 : 0x2, showTime);
        size += 5;
        if (both)
        {
            WriteTime(header[size..], 0x1, decodeTime!.Value);
            size += 5;
        }
        if (stream.StreamIdExtension is { } extension)
        {
            header[size++] = 0x0F;
            header[size++] = 0x81;
            header[size++] = extension;
        }
        header = header[..size];

        var total = header.Length + payload.Length;
        var firstRoom = PacketSize - 4 - (clock is null ? keyFrame || jump ? 2 : 0 : 8);
        var needed = total <= firstRoom ? 1 : 1 + (total - firstRoom + PacketSize - 5) / (PacketSize - 4);
        var packets = needed;
        if (last)
        {
            // Stretch the last frame over a few more packets, so that the counter ends on a full round.
            packets += (16 - (track.Packets + needed) % 16) % 16;
            packets = Math.Min(packets, Math.Max(needed, total));
        }

        var written = 0;
        for (var i = 0; i < packets; i++)
        {
            var packet = _output.GetSpan(PacketSize)[..PacketSize];
            var first = i == 0;
            var fieldSize = first ? PacketSize - 4 - firstRoom : 0;
            var room = PacketSize - 4 - fieldSize;
            // Leave at least one byte for each packet that still has to come.
            var count = Math.Min(room, total - written - (packets - i - 1));
            if (count < room)
                fieldSize = PacketSize - 4 - count;

            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | (track.Pid >> 8));
            packet[2] = (byte)track.Pid;
            packet[3] = (byte)((fieldSize > 0 ? 0x30 : 0x10) | (track.Packets++ & 0xF));
            var pos = 4;
            if (fieldSize > 0)
            {
                packet[pos++] = (byte)(fieldSize - 1);
                if (fieldSize > 1)
                {
                    var flags = pos++;
                    packet[flags] = (byte)(first ? (keyFrame ? 0x40 : 0) | (jump ? 0x80 : 0) : 0);
                    if (first && clock is { } reference)
                    {
                        packet[flags] |= 0x10;
                        var value = reference & TimeMask;
                        packet[pos++] = (byte)(value >> 25);
                        packet[pos++] = (byte)(value >> 17);
                        packet[pos++] = (byte)(value >> 9);
                        packet[pos++] = (byte)(value >> 1);
                        packet[pos++] = (byte)(((value & 1) << 7) | 0x7E);
                        packet[pos++] = 0;
                    }
                    packet[pos..(4 + fieldSize)].Fill(0xFF);
                    pos = 4 + fieldSize;
                }
            }
            for (; count > 0 && written < header.Length; count--)
                packet[pos++] = header[written++];
            if (count > 0)
            {
                payload.Slice(written - header.Length, count).CopyTo(packet[pos..]);
                written += count;
            }
            Advance();
        }
    }

    /// <summary>Ends the piece: the tables are repeated until they too have gone a full round.</summary>
    public void Finish()
    {
        while (_tables < TablesPerPiece)
            WriteTables();
    }

    private void WriteSection(int pid, byte[] section)
    {
        var packet = _output.GetSpan(PacketSize)[..PacketSize];
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (_tables & 0xF));
        packet[4] = 0; // The section starts right here.
        section.CopyTo(packet[5..]);
        packet[(5 + section.Length)..].Fill(0xFF);
        Advance();
    }

    private void Advance()
    {
        _output.Advance(PacketSize);
        BytesWritten += PacketSize;
    }

    private static void WriteTime(Span<byte> target, int marker, long time)
    {
        var value = time & TimeMask;
        target[0] = (byte)((marker << 4) | (int)((value >> 29) & 0x0E) | 1);
        target[1] = (byte)(value >> 22);
        target[2] = (byte)((value >> 14) | 1);
        target[3] = (byte)(value >> 7);
        target[4] = (byte)((value << 1) | 1);
    }

    /// <summary>Adds the checksum that ends every table.</summary>
    private static byte[] Section(ReadOnlySpan<byte> content)
    {
        if (content.Length + 4 > PacketSize - 5)
            throw new InvalidOperationException("The programme has too many tracks for one table.");
        var section = new byte[content.Length + 4];
        content.CopyTo(section);
        var crc = 0xFFFFFFFF;
        foreach (var value in content)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(section.AsSpan(content.Length), crc);
        return section;
    }
}
