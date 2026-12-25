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
/// While nothing is on, the still clip of <see cref="Filler"/> fills the time, so the stream never runs dry.
/// </summary>
public sealed class LiveChannel(IGuide schedule, ITitles library, TimeProvider time)
{
    /// <summary>
    /// The playlist ends this many pieces after the one that is on. Players start a live playlist
    /// three pieces from its end, which this way is the piece that is on right now.
    /// </summary>
    public const int ListedAhead = 2;

    /// <summary>How far ahead the pieces are planned. A change to the programme takes this long to reach the stream.</summary>
    public static readonly TimeSpan Ahead = TimeSpan.FromSeconds(30);

    /// <summary>How far back the playlist reaches.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(90);

    /// <summary>A piece can still be fetched this long after its time, for players that fell behind.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>The plain stream sends a piece this long before its time on air.</summary>
    public static readonly TimeSpan PlainLead = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan JoinBack = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(1);
    private const double ShortestPiece = 0.5;

    private readonly SemaphoreSlim _advance = new(1, 1);
    private readonly List<LivePiece> _pieces = [];
    private long _sequence = -1;
    private long _breaks;
    private DateTime _cursor;
    private DateTime _advanced;
    private (long Airing, int Index) _last = (0, -1);
    private long _fillerRun;
    private int _longest = 6;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The live playlist, or null when there is nothing to list.</summary>
    public async Task<string?> PlaylistAsync(CancellationToken ct)
    {
        await AdvanceAsync(ct);
        var now = Now;
        List<LivePiece> listed;
        lock (_pieces)
        {
            var first = _pieces.FindIndex(p => p.End > now - Window);
            if (first < 0)
                return null;
            var current = _pieces.FindIndex(first, p => p.End > now);
            var last = current < 0 ? _pieces.Count - 1 : Math.Min(_pieces.Count - 1, current + ListedAhead);
            listed = _pieces.GetRange(first, last - first + 1);
        }

        // Players may only see this number grow. A length may round down to it.
        _longest = Math.Max(_longest, (int)Math.Round(listed.Max(p => p.Duration), MidpointRounding.AwayFromZero));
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
    /// Null when it is not yet time to send it.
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

    /// <summary>Plans the pieces up to half a minute ahead, and forgets the ones that are long over.</summary>
    private async Task AdvanceAsync(CancellationToken ct)
    {
        await _advance.WaitAsync(ct);
        try
        {
            var now = Now;
            if (now - _advanced < Pause && now >= _advanced)
                return;
            _advanced = now;
            var horizon = now + Ahead;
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
                    _last = (0, -1);
                    fresh = true;
                }
            }
            if (_cursor >= horizon)
                return;

            // The programmes from here to the horizon that a stream can carry. The rest of the time gets the still clip.
            var programmes = new List<(GuideEntry Entry, MediaEntry Media)>();
            foreach (var entry in await schedule.GuideAsync(_cursor, horizon.AddSeconds(Filler.Seconds), ct))
            {
                // On a new start nothing is listed of a programme that is already over.
                if (entry.End <= _cursor + Slack || (fresh && entry.End <= now))
                    continue;
                if (await library.GetAsync(entry.Airing.MediaId, ct) is { } media && TsPiece.Carries(media.Manifest.Video.CodecName))
                    programmes.Add((entry, media));
            }

            var next = 0;
            while (_cursor < horizon)
            {
                while (next < programmes.Count && programmes[next].Entry.End <= _cursor + Slack)
                    next++;
                if (next == programmes.Count)
                {
                    AddFiller(DateTime.MaxValue);
                    continue;
                }

                var (programme, title) = programmes[next];
                var starts = title.VideoStarts;
                var begin = programme.Airing.Start;
                var index = 0;
                if (begin < _cursor - Slack)
                {
                    // The programme is under way. A new start joins it with the piece that is on at this moment.
                    // Otherwise it comes in with its next piece, and the still clip fills the time until then.
                    var offset = (_cursor - begin).TotalSeconds;
                    if (fresh && _last.Index < 0)
                    {
                        while (index + 1 < starts.Length - 1 && starts[index + 1] - starts[0] <= offset + 0.001)
                            index++;
                    }
                    else
                    {
                        while (index < starts.Length - 1 && starts[index] - starts[0] < offset - 0.001)
                            index++;
                    }
                }
                var first = index < starts.Length - 1 ? begin.AddSeconds(starts[index] - starts[0]) : programme.End;
                if (first > programme.End)
                    first = programme.End;
                if (first > _cursor + Slack)
                {
                    AddFiller(first);
                    continue;
                }

                for (; index < starts.Length - 1; index++)
                {
                    var start = begin.AddSeconds(starts[index] - starts[0]);
                    if (start >= horizon)
                        return;
                    var left = (programme.End - start).TotalSeconds;
                    if (left < ShortestPiece)
                        break;
                    var length = starts[index + 1] - starts[index];
                    int? keep = left < length - 0.001 ? (int)Math.Round(left * 1000) : null;
                    Add(programme.Airing.Id, title.Id, index, keep is { } ms ? ms / 1000.0 : length, keep, start, title.Title);
                }
                // Time that is left after the last piece gets the still clip, unless it is too short for a piece.
                if ((programme.End - _cursor).TotalSeconds < ShortestPiece)
                {
                    if (programme.End > _cursor)
                        _cursor = programme.End;
                    next++;
                }
            }
        }
        finally
        {
            _advance.Release();
        }
    }

    /// <summary>Adds one round of the still clip at the cursor. It is cut short where a programme starts at <paramref name="until"/>.</summary>
    private void AddFiller(DateTime until)
    {
        var left = until == DateTime.MaxValue ? double.MaxValue : (until - _cursor).TotalSeconds;
        if (left < ShortestPiece)
        {
            _cursor = until;
            return;
        }
        // A run of rounds counts as one programme. A new run starts where a programme came in between.
        var index = _last.Airing == _fillerRun && _fillerRun < 0 ? _last.Index + 1 : 0;
        if (index == 0)
            _fillerRun--;
        int? keep = left < Filler.Seconds - 0.001 ? (int)Math.Round(left * 1000) : null;
        Add(_fillerRun, Filler.MediaId, index, keep is { } ms ? ms / 1000.0 : Filler.Seconds, keep, _cursor, "", index % Filler.Rounds == 0);
    }

    private void Add(long airing, int mediaId, int index, double duration, int? keepMs, DateTime start, string title, bool restart = false)
    {
        var isBreak = restart || _last != (airing, index - 1);
        lock (_pieces)
        {
            _pieces.Add(new LivePiece(_sequence++, _breaks, airing, mediaId, index, duration, keepMs, start, isBreak, title));
            if (isBreak)
                _breaks++;
        }
        _last = (airing, index);
        _cursor = start.AddSeconds(duration);
    }
}
