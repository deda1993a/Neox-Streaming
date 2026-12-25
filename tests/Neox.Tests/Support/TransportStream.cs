namespace Neox.Tests.Support;

/// <summary>One packet with a time stamp, as a player finds it in a transport stream.</summary>
public sealed record TsUnit(int Pid, long ShowTime, long DecodeTime, int Bytes, bool Jump);

/// <summary>Reads a transport stream the way a player does, and notes everything that is wrong with it.</summary>
public sealed class TransportStream
{
    public List<string> Faults { get; } = [];
    public Dictionary<int, int> PacketsPerPid { get; } = [];
    public List<TsUnit> Units { get; } = [];
    public List<long> Clocks { get; } = [];
    public List<(int Version, List<(int Pid, int Type, string? Language)> Tracks)> Maps { get; } = [];
    public int ClockPid { get; private set; }

    /// <summary>The pictures or sound frames of each track, joined up as a decoder gets them.</summary>
    public Dictionary<int, MemoryStream> Payload { get; } = [];

    public IEnumerable<TsUnit> Of(int pid) => Units.Where(u => u.Pid == pid);

    public static TransportStream Read(ReadOnlySpan<byte> data)
    {
        var stream = new TransportStream();
        if (data.Length % 188 != 0)
            stream.Faults.Add($"{data.Length} bytes is not a whole number of packets");
        var counters = new Dictionary<int, int>();
        var open = new Dictionary<int, (long Show, long Decode, int Bytes, bool Jump)>();
        for (var at = 0; at + 188 <= data.Length; at += 188)
        {
            var packet = data.Slice(at, 188);
            if (packet[0] != 0x47)
            {
                stream.Faults.Add($"packet {at / 188} doesn't start with 0x47");
                continue;
            }
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            var starts = (packet[1] & 0x40) != 0;
            var control = (packet[3] >> 4) & 3;
            var counter = packet[3] & 0xF;
            if (pid == 0x1FFF)
                continue;
            var pos = 4;
            var jump = false;
            if ((control & 2) != 0)
            {
                var length = packet[4];
                pos = 5 + length;
                if (length > 183)
                    stream.Faults.Add($"packet {at / 188}: the adaptation field is too long");
                if (length > 0)
                {
                    jump = (packet[5] & 0x80) != 0;
                    if ((packet[5] & 0x10) != 0)
                        stream.Clocks.Add(((long)packet[6] << 25) | ((long)packet[7] << 17) | ((long)packet[8] << 9) | ((long)packet[9] << 1) | (uint)(packet[10] >> 7));
                }
            }
            if ((control & 1) == 0)
                continue;
            if (counters.TryGetValue(pid, out var last) && ((last + 1) & 0xF) != counter && !jump)
                stream.Faults.Add($"packet {at / 188}: the counter of pid {pid:X} goes from {last} to {counter}");
            counters[pid] = counter;
            stream.PacketsPerPid[pid] = stream.PacketsPerPid.GetValueOrDefault(pid) + 1;
            if (pos >= 188)
            {
                stream.Faults.Add($"packet {at / 188}: no payload where one is announced");
                continue;
            }

            if (pid is 0 or 0x1000)
            {
                if (!starts)
                    continue;
                var section = packet[(pos + 1 + packet[pos])..];
                var length = ((section[1] & 0xF) << 8) | section[2];
                if (Crc(section[..(3 + length)]) != 0)
                    stream.Faults.Add($"packet {at / 188}: the table of pid {pid:X} has a wrong checksum");
                if (pid == 0x1000)
                    stream.ReadMap(section, length);
                continue;
            }

            if (starts)
            {
                if (open.Remove(pid, out var done))
                    stream.Units.Add(new TsUnit(pid, done.Show, done.Decode, done.Bytes, done.Jump));
                if (packet[pos] != 0 || packet[pos + 1] != 0 || packet[pos + 2] != 1)
                {
                    stream.Faults.Add($"packet {at / 188}: pid {pid:X} doesn't start a packet where it says it does");
                    continue;
                }
                var flags = packet[pos + 7];
                var headerLength = packet[pos + 8];
                var show = (flags & 0x80) != 0 ? Stamp(packet[(pos + 9)..]) : -1;
                var decode = (flags & 0x40) != 0 ? Stamp(packet[(pos + 14)..]) : show;
                open[pid] = (show, decode, 188 - (pos + 9 + headerLength), jump);
                stream.Keep(pid, packet[(pos + 9 + headerLength)..]);
            }
            else if (open.TryGetValue(pid, out var unit))
            {
                open[pid] = unit with { Bytes = unit.Bytes + 188 - pos };
                stream.Keep(pid, packet[pos..]);
            }
        }
        foreach (var (pid, unit) in open)
            stream.Units.Add(new TsUnit(pid, unit.Show, unit.Decode, unit.Bytes, unit.Jump));
        return stream;
    }

    private void Keep(int pid, ReadOnlySpan<byte> data)
    {
        if (!Payload.TryGetValue(pid, out var payload))
            Payload[pid] = payload = new MemoryStream();
        payload.Write(data);
    }

    /// <summary>How often a byte pattern occurs in the data of a track.</summary>
    public int Count(int pid, ReadOnlySpan<byte> pattern)
    {
        var data = Payload[pid].ToArray().AsSpan();
        var count = 0;
        for (int at; (at = data.IndexOf(pattern)) >= 0; data = data[(at + pattern.Length)..])
            count++;
        return count;
    }

    private void ReadMap(ReadOnlySpan<byte> section, int length)
    {
        var version = (section[5] >> 1) & 0x1F;
        ClockPid = ((section[8] & 0x1F) << 8) | section[9];
        var at = 12 + (((section[10] & 0xF) << 8) | section[11]);
        var tracks = new List<(int, int, string?)>();
        while (at < 3 + length - 4)
        {
            var type = section[at];
            var pid = ((section[at + 1] & 0x1F) << 8) | section[at + 2];
            var infoLength = ((section[at + 3] & 0xF) << 8) | section[at + 4];
            var info = section.Slice(at + 5, infoLength);
            string? language = null;
            for (var i = 0; i + 2 <= info.Length; i += 2 + info[i + 1])
            {
                if (info[i] == 0x0A && info[i + 1] >= 3)
                    language = System.Text.Encoding.ASCII.GetString(info.Slice(i + 2, 3));
            }
            tracks.Add((pid, type, language));
            at += 5 + infoLength;
        }
        if (Maps.Count == 0 || Maps[^1].Version != version || !Maps[^1].Tracks.SequenceEqual(tracks))
            Maps.Add((version, tracks));
    }

    private static long Stamp(ReadOnlySpan<byte> b) =>
        ((long)((b[0] >> 1) & 7) << 30) | ((long)b[1] << 22) | ((long)(b[2] >> 1) << 15) | ((long)b[3] << 7) | (uint)(b[4] >> 1);

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var value in data)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }
}
