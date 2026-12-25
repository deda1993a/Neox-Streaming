using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Streaming;
using Neox.Server.Tv;
using Neox.Shared;
using Neox.Tests.Support;

namespace Neox.Tests;

public class LiveChannelTests
{
    private static readonly DateTime Noon = new(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);
    private readonly FakeTime _time = new(new DateTimeOffset(Noon));
    private readonly FakeGuide _guide = new();
    private readonly FakeTitles _titles = new();
    private readonly LiveChannel _channel;

    public LiveChannelTests() => _channel = new LiveChannel(_guide, _titles, _time);

    /// <summary>Puts a title with chunks of the given lengths into the library and on air.</summary>
    private void Air(int mediaId, DateTime start, double[] chunks, string codec = "h264", double? cutAfter = null)
    {
        _titles.Add(mediaId, chunks, codec);
        var airing = new Airing { Id = 100 + _guide.Entries.Count, MediaId = mediaId, Start = start, SlotStart = start, DurationSeconds = chunks.Sum() };
        _guide.Entries.Add(new GuideEntry(airing, cutAfter is { } cut ? start.AddSeconds(cut) : airing.End));
    }

    private static double[] Chunks(int count, double seconds = 6) => Enumerable.Repeat(seconds, count).ToArray();

    /// <summary>Lets the clock run and collects every piece the plain stream is given, in order.</summary>
    private async Task<List<LivePiece>> PlayAsync(double seconds, double step = 0.5)
    {
        var pieces = new List<LivePiece>();
        for (var passed = 0.0; passed <= seconds; passed += step, _time.Advance(step))
        {
            while (await _channel.NextAsync(pieces.Count == 0 ? null : pieces[^1].Sequence, CancellationToken.None) is { } piece)
                pieces.Add(piece);
        }
        return pieces;
    }

    private sealed record Listed(long Sequence, string File, double Duration, bool Break, DateTime Start)
    {
        public DateTime End => Start.AddSeconds(Duration);
    }

    /// <summary>Reads the playlist the way a player does. The times on air come from its date lines.</summary>
    private async Task<List<Listed>> ListAsync()
    {
        var text = await _channel.PlaylistAsync(CancellationToken.None);
        Assert.NotNull(text);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var sequence = long.Parse(lines.Single(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:"))[22..]);
        var listed = new List<Listed>();
        var mark = false;
        var duration = 0.0;
        var start = DateTime.MinValue;
        foreach (var line in lines)
        {
            if (line == "#EXT-X-DISCONTINUITY")
                mark = true;
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:"))
                start = DateTime.Parse(line[25..], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
            else if (line.StartsWith("#EXTINF:"))
                duration = double.Parse(line[8..line.IndexOf(',')], System.Globalization.CultureInfo.InvariantCulture);
            else if (!line.StartsWith('#'))
            {
                listed.Add(new Listed(sequence + listed.Count, line, duration, mark, start));
                mark = false;
                start = start.AddSeconds(duration);
            }
        }
        return listed;
    }

    private static void AssertNoGapsOrOverlaps(List<LivePiece> pieces)
    {
        foreach (var (earlier, later) in pieces.Zip(pieces.Skip(1)))
        {
            Assert.Equal(earlier.Sequence + 1, later.Sequence);
            Assert.InRange((later.Start - earlier.End).TotalSeconds, -0.001, 0.5);
        }
    }

    [Fact]
    public async Task While_nothing_is_on_the_still_clip_fills_the_time()
    {
        var pieces = await PlayAsync(60);

        Assert.All(pieces, p => Assert.Equal((Filler.MediaId, Filler.Seconds, null), (p.MediaId, p.Duration, p.KeepMs)));
        Assert.Equal(Enumerable.Range(pieces[0].Index, pieces.Count), pieces.Select(p => p.Index));
        Assert.All(pieces.Skip(1), p => Assert.False(p.Break));
        AssertNoGapsOrOverlaps(pieces);
        // A player that tunes in gets the round that is on at that moment.
        Assert.InRange((Noon - pieces[0].Start).TotalSeconds, 0, Filler.Seconds);
    }

    [Fact]
    public async Task A_programme_starts_at_its_time_in_the_guide_and_the_still_clip_makes_way()
    {
        Air(1, Noon.AddSeconds(40), Chunks(5));

        var pieces = await PlayAsync(120);

        AssertNoGapsOrOverlaps(pieces);
        var programme = pieces.Where(p => p.MediaId == 1).ToList();
        Assert.Equal([0, 1, 2, 3, 4], programme.Select(p => p.Index));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => Noon.AddSeconds(40 + 6 * i)), programme.Select(p => p.Start));
        Assert.True(programme[0].Break);
        Assert.All(programme.Skip(1), p => Assert.False(p.Break));

        // The round of the still clip before it is cut short, and a new run of rounds starts when the programme is over.
        var before = pieces[pieces.IndexOf(programme[0]) - 1];
        Assert.Equal(Filler.MediaId, before.MediaId);
        Assert.Equal(Noon.AddSeconds(40), before.End);
        Assert.Equal((int)Math.Round(before.Duration * 1000), before.KeepMs);
        var after = pieces[pieces.IndexOf(programme[^1]) + 1];
        Assert.Equal((Filler.MediaId, 0, true, Noon.AddSeconds(70)), (after.MediaId, after.Index, after.Break, after.Start));
    }

    [Fact]
    public async Task Whoever_tunes_in_during_a_programme_gets_the_piece_that_is_on()
    {
        Air(1, Noon.AddSeconds(-100), Chunks(40));

        var pieces = await PlayAsync(12);

        // 100 seconds in, the 17th chunk is on: it runs from 96 to 102 seconds.
        Assert.Equal((1, 16), (pieces[0].MediaId, pieces[0].Index));
        Assert.Equal(Noon.AddSeconds(-4), pieces[0].Start);
        AssertNoGapsOrOverlaps(pieces);
    }

    [Fact]
    public async Task The_playlist_ends_two_pieces_after_the_one_that_is_on()
    {
        Air(1, Noon.AddSeconds(-100), Chunks(40));

        var listed = await ListAsync();

        // Players start three pieces from the end, so with the piece that is on now.
        Assert.Equal("1/16.ts", listed[^3].File);
        Assert.Equal(["1/17.ts", "1/18.ts"], listed.TakeLast(2).Select(l => l.File));
        // It reaches back as well, for players that want a few pieces before they start.
        Assert.True(listed.Count >= 6);
        Assert.True(listed[0].Break);
    }

    [Fact]
    public async Task The_piece_that_is_on_stays_third_from_the_end_whatever_the_chunk_length()
    {
        // Chunks of 10 and of 2.5 seconds, and the still clip in between.
        Air(1, Noon.AddSeconds(5), Chunks(6, 10));
        Air(2, Noon.AddSeconds(100), Chunks(20, 2.5));

        var files = new HashSet<string>();
        for (var second = 0; second < 170; second++, _time.Advance(1))
        {
            var listed = await ListAsync();
            var now = _time.UtcNow;
            var onAir = listed[^3];
            Assert.True(onAir.Start <= now.AddSeconds(0.001) && now < onAir.End.AddSeconds(0.5),
                $"at {second} s the third piece from the end is {onAir.File}, on from {onAir.Start:mm:ss.fff} to {onAir.End:mm:ss.fff}");
            files.UnionWith(listed.Select(l => l.File));
        }
        Assert.Contains("1/5.ts", files);
        Assert.Contains("2/19.ts", files);
        Assert.Contains(files, file => file.StartsWith("0/"));
    }

    [Fact]
    public async Task A_programme_that_the_next_one_cuts_off_ends_inside_a_piece()
    {
        Air(1, Noon.AddSeconds(10), Chunks(10), cutAfter: 45);
        Air(2, Noon.AddSeconds(55), Chunks(3));

        var pieces = await PlayAsync(90);

        AssertNoGapsOrOverlaps(pieces);
        var first = pieces.Where(p => p.MediaId == 1).ToList();
        // 45 seconds are seven whole chunks and three seconds of the eighth.
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], first.Select(p => p.Index));
        Assert.Equal((3000, 3.0, "1/7-3000.ts"), (first[^1].KeepMs, first[^1].Duration, first[^1].File));
        var second = pieces.First(p => p.MediaId == 2);
        Assert.Equal((Noon.AddSeconds(55), true), (second.Start, second.Break));
        Assert.Equal(first[^1].End, second.Start);
    }

    [Fact]
    public async Task A_leftover_too_short_for_a_piece_is_dropped()
    {
        Air(1, Noon.AddSeconds(10), Chunks(10), cutAfter: 36.2);
        Air(2, Noon.AddSeconds(46.2), Chunks(3));

        var pieces = await PlayAsync(70);

        Assert.Equal([0, 1, 2, 3, 4, 5], pieces.Where(p => p.MediaId == 1).Select(p => p.Index));
        Assert.Equal(Noon.AddSeconds(46.2), pieces.First(p => p.MediaId == 2).Start);
        AssertNoGapsOrOverlaps(pieces);
    }

    [Fact]
    public async Task Video_that_a_transport_stream_cannot_carry_gets_the_still_clip_instead()
    {
        Air(1, Noon.AddSeconds(10), Chunks(5), codec: "av1");

        var pieces = await PlayAsync(60);

        Assert.All(pieces, p => Assert.Equal(Filler.MediaId, p.MediaId));
        AssertNoGapsOrOverlaps(pieces);
    }

    [Fact]
    public async Task The_plain_stream_gets_a_piece_six_seconds_before_its_time()
    {
        Air(1, Noon.AddSeconds(-3), Chunks(20));

        var first = await _channel.NextAsync(null, CancellationToken.None);
        var second = await _channel.NextAsync(first!.Sequence, CancellationToken.None);
        Assert.Equal((0, 1), (first.Index, second!.Index));
        // The third chunk starts in nine seconds: not yet.
        Assert.Null(await _channel.NextAsync(second.Sequence, CancellationToken.None));

        _time.Advance(3.5);
        Assert.Equal(2, (await _channel.NextAsync(second.Sequence, CancellationToken.None))!.Index);
    }

    [Fact]
    public async Task Only_pieces_of_about_now_can_be_fetched()
    {
        Air(1, Noon.AddSeconds(-100), Chunks(200));
        await ListAsync();

        Assert.NotNull(_channel.Find(1, 16, null));
        Assert.Null(_channel.Find(1, 3, null));
        Assert.Null(_channel.Find(1, 40, null));
        Assert.Null(_channel.Find(1, 16, 3000));

        // Four minutes later that piece is gone for good.
        for (var i = 0; i < 48; i++, _time.Advance(5))
            await ListAsync();
        Assert.Null(_channel.Find(1, 16, null));
    }

    [Fact]
    public async Task The_numbers_of_the_playlist_follow_the_rules_for_live_playlists()
    {
        Air(1, Noon.AddSeconds(20), Chunks(4));
        Air(2, Noon.AddSeconds(60), Chunks(4, 8));
        var names = new Dictionary<long, string>();
        List<Listed>? before = null;
        long breaksBefore = 0;

        for (var second = 0; second < 240; second += 2, _time.Advance(2))
        {
            var text = (await _channel.PlaylistAsync(CancellationToken.None))!;
            var listed = await ListAsync();
            var breaks = long.Parse(text.Split('\n').Single(l => l.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:"))[30..]);
            var target = int.Parse(text.Split('\n').Single(l => l.StartsWith("#EXT-X-TARGETDURATION:"))[22..]);

            // A number always names the same piece, and no piece is longer than announced.
            foreach (var piece in listed)
                Assert.Equal(names.GetValueOrDefault(piece.Sequence, piece.File), names[piece.Sequence] = piece.File);
            Assert.All(listed, piece => Assert.True(Math.Round(piece.Duration, MidpointRounding.AwayFromZero) <= target));
            if (before is not null)
            {
                // The count of breaks grows by the breaks that dropped off the top of the list.
                Assert.True(listed[0].Sequence >= before[0].Sequence);
                Assert.Equal(before.Count(piece => piece.Sequence < listed[0].Sequence && piece.Break), breaks - breaksBefore);
            }
            (before, breaksBefore) = (listed, breaks);
        }
        Assert.Contains("1/3.ts", names.Values);
        Assert.Contains("2/3.ts", names.Values);
    }

    [Fact]
    public async Task After_a_long_silence_the_channel_starts_again_at_now()
    {
        Air(1, Noon.AddSeconds(-100), Chunks(400));
        var early = await PlayAsync(10);

        // Nobody asks for ten minutes.
        _time.Advance(600);
        var late = await PlayAsync(10);

        var now = _time.UtcNow.AddSeconds(-10.5);
        Assert.True(late[0].Start <= now && now < late[0].End);
        Assert.True(late[0].Sequence > early[^1].Sequence);
        // The old pieces are gone, and the list starts with a break.
        var listed = await ListAsync();
        Assert.True(listed[0].Break);
        Assert.True(listed[0].Sequence > early[^1].Sequence);
    }

    private sealed class FakeGuide : IGuide
    {
        public List<GuideEntry> Entries { get; } = [];

        public Task<List<GuideEntry>> GuideAsync(DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult(Entries.Where(e => e.End > from && e.Airing.Start < to).OrderBy(e => e.Airing.Start).ToList());
    }

    private sealed class FakeTitles : ITitles
    {
        private readonly Dictionary<int, MediaEntry> _titles = [];

        public void Add(int id, double[] chunks, string codec) => _titles[id] = new MediaEntry(id, $"title-{id}", $"Title {id}", new MediaManifest
        {
            Id = $"title-{id}", Title = $"Title {id}", Duration = chunks.Sum(), TimeOffset = 1,
            Video = new VideoTrack
            {
                Id = "v", Codec = codec, CodecName = codec, InitFile = "v/init.mp4", FirstTime = 1,
                Segments = chunks.Select((seconds, i) => new Segment($"v/{i:D5}.m4s", seconds, 1000)).ToList(),
            },
        });

        public Task<MediaEntry?> GetAsync(int id, CancellationToken ct = default) => Task.FromResult(_titles.GetValueOrDefault(id));
    }
}
