using System.Globalization;
using System.Text;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Tv;

namespace Neox.Server.Streaming;

/// <summary>One piece of the channel as outside players get it: a video chunk of a programme, at its time on air.</summary>
/// <param name="Sequence">Counts the pieces of the channel, as live playlists need it.</param>
/// <param name="BreaksBefore">How many changes of programme came before this piece.</param>
/// <param name="KeepMs">Set when the next programme cuts this one off inside the piece: only so many milliseconds are sent.</param>
/// <param name="Break">The piece doesn't follow on from the one before it, as at a change of programme.</param>
/// <param name="Card">For a round of the still clip: the card it shows. Null for the built-in picture, and for programmes.</param>
public sealed record LivePiece(
    long Sequence, long BreaksBefore, long AiringId, int MediaId, int Index, double Duration, int? KeepMs, DateTime Start, bool Break, string Title,
    Card? Card = null)
{
    public DateTime End => Start.AddSeconds(Duration);
    public string File => $"{MediaId}/{Index}{(KeepMs is { } keep ? $"-{keep}" : "")}{(Card is null ? "" : $"_{Card.Id}")}.ts";
}

/// <summary>
/// The TV channel as one endless stream for outside players. It follows the programme guide by the clock:
/// whoever tunes in gets what is on at that moment, and one programme runs on into the next.
/// While nothing is on, the still clip of <see cref="Filler"/> fills the time, so the stream never runs dry.
/// It shows the card that says which programmes come next.
/// </summary>
/// <param name="channel">The channel's settings as they are now, for the card. Without it the still clip shows its built-in picture.</param>
public sealed class LiveChannel(IGuide schedule, ITitles library, TimeProvider time, Func<ChannelSettings>? channel = null)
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
    private string? _fillerCard;
    private Card? _card;
    private bool _cardIsFresh;
    private bool _lastIsCut;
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
    /// <param name="card">For a round of the still clip that shows a card: the letters that stand for the card.</param>
    public LivePiece? Find(int mediaId, int index, int? keepMs, string? card = null)
    {
        lock (_pieces)
            return _pieces.FirstOrDefault(p => p.MediaId == mediaId && p.Index == index && p.KeepMs == keepMs && p.Card?.Id == card);
    }

    /// <summary>
    /// The card for a moment: the programme that is on then, if any, and the ones after it, as far as a stream can carry them.
    /// Null when no programme is coming.
    /// </summary>
    /// <param name="over">A programme that is left out: it is still on by the clock, but it has sent its last picture.</param>
    public async Task<Card?> CardAsync(DateTime at, CancellationToken ct, long? over = null)
    {
        if (channel is null)
            return null;
        var coming = new List<GuideEntry>();
        // A few more are read than a card names, in case a stream can't carry some of them.
        foreach (var entry in await schedule.FromAsync(at, Card.MaxEntries + 5, ct))
        {
            if (coming.Count == Card.MaxEntries)
                break;
            if (entry.Airing.Id == over)
                continue;
            if (await library.GetAsync(entry.Airing.MediaId, ct) is { } media && TsPiece.Carries(media.Manifest.Video.CodecName))
                coming.Add(entry);
        }
        return Card.Make(channel(), coming, at);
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
            // The card is made anew each time pieces are planned, so a change to the programme reaches it as fast as it reaches the stream.
            _cardIsFresh = false;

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
                    await AddFillerAsync(DateTime.MaxValue, ct);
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
                    // A programme that waits for its next piece is on now, and the card says so.
                    // One whose pictures ended before its time in the guide is over: the card names what comes after it.
                    await AddFillerAsync(first, ct, index < starts.Length - 1 ? null : programme.Airing.Id);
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
                    // After a programme other programmes come next than before it.
                    _cardIsFresh = false;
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
    /// <param name="over">A programme that the card leaves out, because it has sent its last picture.</param>
    private async Task AddFillerAsync(DateTime until, CancellationToken ct, long? over = null)
    {
        var left = until == DateTime.MaxValue ? double.MaxValue : (until - _cursor).TotalSeconds;
        if (left < ShortestPiece)
        {
            _cursor = until;
            return;
        }
        if (!_cardIsFresh)
        {
            _card = await CardAsync(_cursor, ct, over);
            _cardIsFresh = true;
        }
        // A run of rounds counts as one programme. A new run starts where a programme came in between,
        // where the card changes, since another picture is another clip, and after a round that was cut short,
        // since the times of the next round would not follow it.
        var index = _last.Airing == _fillerRun && _fillerRun < 0 && _fillerCard == _card?.Id && !_lastIsCut ? _last.Index + 1 : 0;
        if (index == 0)
        {
            _fillerRun--;
            _fillerCard = _card?.Id;
        }
        int? keep = left < Filler.Seconds - 0.001 ? (int)Math.Round(left * 1000) : null;
        Add(_fillerRun, Filler.MediaId, index, keep is { } ms ? ms / 1000.0 : Filler.Seconds, keep, _cursor, _card?.Heading ?? "", index % Filler.Rounds == 0, _card);
    }

    private void Add(long airing, int mediaId, int index, double duration, int? keepMs, DateTime start, string title, bool restart = false, Card? card = null)
    {
        var isBreak = restart || _last != (airing, index - 1);
        lock (_pieces)
        {
            _pieces.Add(new LivePiece(_sequence++, _breaks, airing, mediaId, index, duration, keepMs, start, isBreak, title, card));
            if (isBreak)
                _breaks++;
        }
        _last = (airing, index);
        _lastIsCut = keepMs is not null;
        _cursor = start.AddSeconds(duration);
    }
}
