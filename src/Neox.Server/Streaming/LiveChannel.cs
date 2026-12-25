using System.Globalization;
using System.Text;
using Neox.Server.Services;
using Neox.Server.Tv;

namespace Neox.Server.Streaming;

/// <summary>One piece of the channel as outside players get it: a video chunk of a programme, at its time on air.</summary>
/// <param name="Sequence">Counts the pieces of the channel, as live playlists need it.</param>
/// <param name="BreaksBefore">How many changes of programme came before this piece.</param>
/// <param name="KeepMs">Set when the next programme cuts this one off inside the piece: only so many milliseconds are sent.</param>
/// <param name="Break">The piece doesn't follow on from the one before it, as at a change of programme.</param>
public sealed record LivePiece(
    long Sequence, long BreaksBefore, long AiringId, int MediaId, int Index, double Duration, int? KeepMs, DateTime Start, bool Break, string Title)
{
    public DateTime End => Start.AddSeconds(Duration);
    public string File => KeepMs is { } keep ? $"{MediaId}/{Index}-{keep}.ts" : $"{MediaId}/{Index}.ts";
}

/// <summary>
/// The TV channel as one endless stream for outside players. It follows the programme guide by the clock:
/// whoever tunes in gets what is on at that moment, and one programme runs on into the next.
/// </summary>
public sealed class LiveChannel(TvSchedule schedule, Library library, TimeProvider time)
{
    /// <summary>
    /// Pieces are listed this long before their time on air. Players start a live playlist about three pieces
    /// from its end, which with this lead is the piece that is on right now.
    /// </summary>
    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(12);

    /// <summary>How far back the playlist reaches.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(90);

    /// <summary>A piece can still be fetched this long after its time, for players that fell behind.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>The plain stream sends a piece this long before its time on air.</summary>
    public static readonly TimeSpan PlainLead = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan JoinBack = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(400);
    private const double ShortestPiece = 0.5;

    private readonly SemaphoreSlim _advance = new(1, 1);
    private readonly List<LivePiece> _pieces = [];
    private long _sequence = -1;
    private long _breaks;
    private DateTime _cursor;
    private DateTime _advanced;
    private (long Airing, int Index) _last = (-1, -1);
    private int _longest = 6;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The live playlist, or null when nothing is on.</summary>
    public async Task<string?> PlaylistAsync(CancellationToken ct)
    {
        await AdvanceAsync(ct);
        var now = Now;
        List<LivePiece> listed;
        lock (_pieces)
            listed = _pieces.Where(p => p.End > now - Window).ToList();
        if (listed.Count == 0)
            return null;

        // Players may only see this number grow.
        _longest = Math.Max(_longest, (int)Math.Ceiling(listed.Max(p => p.Duration)));
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{_longest}\n#EXT-X-MEDIA-SEQUENCE:{listed[0].Sequence}\n#EXT-X-DISCONTINUITY-SEQUENCE:{listed[0].BreaksBefore}\n");
        foreach (var piece in listed)
        {
            if (piece.Break)
                text.Append("#EXT-X-DISCONTINUITY\n");
            if (piece.Break || piece == listed[0])
                text.Append(CultureInfo.InvariantCulture, $"#EXT-X-PROGRAM-DATE-TIME:{piece.Start:yyyy-MM-ddTHH:mm:ss.fffZ}\n");
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{piece.Duration:F3},{OneLine(piece.Title)}\n{piece.File}\n");
        }
        return text.ToString();
    }

    /// <summary>A piece that players may fetch right now, or null.</summary>
    public LivePiece? Find(int mediaId, int index, int? keepMs)
    {
        lock (_pieces)
            return _pieces.FirstOrDefault(p => p.MediaId == mediaId && p.Index == index && p.KeepMs == keepMs);
    }

    /// <summary>
    /// For the plain stream: the piece after <paramref name="after"/>, or the piece that is on now when that is null.
    /// Null when it is not yet time to send it, or nothing is on.
    /// </summary>
    public async Task<LivePiece?> NextAsync(long? after, CancellationToken ct)
    {
        await AdvanceAsync(ct);
        var now = Now;
        lock (_pieces)
        {
            var next = after is { } sent ? _pieces.FirstOrDefault(p => p.Sequence > sent) : _pieces.FirstOrDefault(p => p.End > now);
            return next is not null && next.Start <= now + PlainLead ? next : null;
        }
    }

    public static string OneLine(string text) => new(text.Where(c => !char.IsControl(c)).ToArray());

    /// <summary>Lists the pieces whose time has come, and forgets the ones that are long over.</summary>
    private async Task AdvanceAsync(CancellationToken ct)
    {
        await _advance.WaitAsync(ct);
        try
        {
            var now = Now;
            if (now - _advanced < Pause && now >= _advanced)
                return;
            _advanced = now;
            var horizon = now + Lead;
            var fresh = false;
            lock (_pieces)
            {
                _pieces.RemoveAll(p => p.End < now - Grace);
                if (_sequence < 0)
                {
                    // The counters start from the clock, so that they also only grow across a restart of the server.
                    _sequence = _breaks = new DateTimeOffset(now).ToUnixTimeSeconds() / 2;
                    _cursor = DateTime.MinValue;
                }
                if (_cursor < now - Window)
                {
                    // Nobody has watched for a while: start again a little before now.
                    _cursor = now - JoinBack;
                    _last = (-1, -1);
                    fresh = true;
                }
            }
            if (_cursor >= horizon)
                return;

            foreach (var entry in await schedule.GuideAsync(_cursor, horizon, ct))
            {
                // On a new start nothing is listed of a programme that is already over.
                if (entry.End <= _cursor.AddMilliseconds(1) || (fresh && entry.End <= now))
                    continue;
                if (entry.Airing.Start >= horizon)
                    break;
                if (await library.GetAsync(entry.Airing.MediaId, ct) is not { } media || !TsPiece.Carries(media.Manifest.Video.CodecName))
                    continue;

                var starts = media.VideoStarts;
                var begin = entry.Airing.Start;
                var index = 0;
                if (begin < _cursor)
                {
                    // Joining a programme that is under way: the piece that is on at this moment.
                    var offset = (_cursor - begin).TotalSeconds + 0.001;
                    while (index + 1 < starts.Length - 1 && starts[index + 1] - starts[0] <= offset)
                        index++;
                }
                for (; index < starts.Length - 1; index++)
                {
                    var start = begin.AddSeconds(starts[index] - starts[0]);
                    if (start >= horizon)
                        return;
                    var left = (entry.End - start).TotalSeconds;
                    if (left < ShortestPiece)
                        break;
                    var length = starts[index + 1] - starts[index];
                    int? keep = left < length - 0.001 ? (int)Math.Round(left * 1000) : null;
                    var duration = keep is { } ms ? ms / 1000.0 : length;
                    var isBreak = _last != (entry.Airing.Id, index - 1);
                    lock (_pieces)
                    {
                        _pieces.Add(new LivePiece(_sequence++, _breaks, entry.Airing.Id, media.Id, index, duration, keep, start, isBreak, media.Title));
                        if (isBreak)
                            _breaks++;
                    }
                    _last = (entry.Airing.Id, index);
                    _cursor = start.AddSeconds(duration);
                }
                var reached = entry.End < horizon ? entry.End : horizon;
                if (reached > _cursor)
                    _cursor = reached;
            }
            // Nothing more is planned before the horizon.
            if (_cursor < horizon)
                _cursor = horizon;
        }
        finally
        {
            _advance.Release();
        }
    }
}
