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
    private readonly LiveChannel _withCards;
    private ChannelSettings _settings = new() { Name = "Test TV", TimeZone = "UTC" };

    public LiveChannelTests()
    {
        _channel = new LiveChannel(_guide, _titles, _time);
        _withCards = new LiveChannel(_guide, _titles, _time, () => _settings);
    }

    /// <summary>Puts a title with chunks of the given lengths into the library and on air.</summary>
    private void Air(int mediaId, DateTime start, double[] chunks, string codec = "h264", double? cutAfter = null)
    {
        _titles.Add(mediaId, chunks, codec);
        var airing = new Airing
        {
            Id = 100 + _guide.Entries.Count, MediaId = mediaId, Start = start, SlotStart = start, DurationSeconds = chunks.Sum(),
            Media = new Media { Id = mediaId, Key = $"title-{mediaId}", Folder = $"title-{mediaId}", Title = $"Title {mediaId}", ManifestJson = "" },
        };
        _guide.Entries.Add(new GuideEntry(airing, cutAfter is { } cut ? start.AddSeconds(cut) : airing.End));
    }

    private static double[] Chunks(int count, double seconds = 6) => Enumerable.Repeat(seconds, count).ToArray();

    /// <summary>Lets the clock run and collects every piece the plain stream is given, in order.</summary>
    private async Task<List<LivePiece>> PlayAsync(double seconds, double step = 0.5, LiveChannel? channel = null)
    {
        var pieces = new List<LivePiece>();
        for (var passed = 0.0; passed <= seconds; passed += step, _time.Advance(step))
        {
            while (await (channel ?? _channel).NextAsync(pieces.Count == 0 ? null : pieces[^1].Sequence, CancellationToken.None) is { } piece)
                pieces.Add(piece);
        }
        return pieces;
    }

    private sealed record Listed(long Sequence, string File, double Duration, bool Break, DateTime Start)
    {
        public DateTime End => Start.AddSeconds(Duration);
    }

    /// <summary>Reads the playlist the way a player does. The times on air come from its date lines.</summary>
    private async Task<List<Listed>> ListAsync(LiveChannel? channel = null)
    {
        var text = await (channel ?? _channel).PlaylistAsync(CancellationToken.None);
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

    [Fact]
    public async Task Before_a_programme_the_still_clip_shows_the_card_that_names_it_and_after_it_a_card_with_what_is_left()
    {
        Air(1, Noon.AddSeconds(40), Chunks(5));
        Air(2, Noon.AddMinutes(30), Chunks(5));

        var pieces = await PlayAsync(120, channel: _withCards);

        AssertNoGapsOrOverlaps(pieces);
        var before = pieces.TakeWhile(p => p.MediaId == Filler.MediaId).ToList();
        Assert.NotEmpty(before);
        Assert.All(before, p =>
        {
            Assert.NotNull(p.Card);
            Assert.Equal("Test TV", p.Card.Channel);
            Assert.Equal(["12:00", "12:30"], p.Card.Entries.Select(e => e.When));
            Assert.Equal(["Title 1", "Title 2"], p.Card.Entries.Select(e => e.Title));
            Assert.Equal("Coming up next", p.Title);
            Assert.EndsWith($"_{p.Card.Id}.ts", p.File);
        });
        // One card is one run of rounds, which the programme cuts short at its time.
        Assert.Single(before.Select(p => p.Card!.Id).Distinct());
        Assert.Equal(Enumerable.Range(before[0].Index, before.Count), before.Select(p => p.Index));
        Assert.Equal(Noon.AddSeconds(40), before[^1].End);

        var programme = pieces.Where(p => p.MediaId == 1).ToList();
        Assert.Equal([0, 1, 2, 3, 4], programme.Select(p => p.Index));
        Assert.All(programme, p => Assert.Null(p.Card));

        // What is over is no longer on the card. Another card is another clip, so the players are told that a new one starts.
        var after = pieces.Skip(pieces.IndexOf(programme[^1]) + 1).ToList();
        Assert.NotEmpty(after);
        Assert.All(after, p => Assert.Equal(["Title 2"], p.Card!.Entries.Select(e => e.Title)));
        Assert.NotEqual(before[0].Card!.Id, after[0].Card!.Id);
        Assert.Equal((0, true), (after[0].Index, after[0].Break));
    }

    [Fact]
    public async Task A_programme_whose_pictures_end_before_its_time_is_up_is_not_on_the_card_that_follows_it()
    {
        // 30 seconds of pictures in a programme that the guide gives 34 seconds, as when the sound of a file is longer than its pictures.
        Air(1, Noon.AddSeconds(20), Chunks(5), cutAfter: 34);
        Air(2, Noon.AddMinutes(30), Chunks(5));

        var pieces = await PlayAsync(100, channel: _withCards);

        AssertNoGapsOrOverlaps(pieces);
        var after = pieces.Skip(pieces.FindLastIndex(p => p.MediaId == 1) + 1).ToList();
        // The still clip takes over where the pictures end, with a round that ends where the guide ends the programme.
        Assert.Equal((Filler.MediaId, Noon.AddSeconds(50), 4000), (after[0].MediaId, after[0].Start, after[0].KeepMs));
        // By the clock the programme is still on then, but the card names only what comes after it, and stays the same.
        Assert.All(after, p => Assert.Equal([("12:30", "Title 2")], p.Card!.Entries.Select(e => (e.When, e.Title))));
        Assert.Single(after.Select(p => p.Card!.Id).Distinct());
        // The times of a round don't follow a round that was cut short, so a new run starts there, and players are told.
        Assert.Equal((0, true), (after[1].Index, after[1].Break));
        Assert.Equal(Enumerable.Range(0, after.Count - 1), after.Skip(1).Select(p => p.Index));
        Assert.All(after.Skip(2), p => Assert.False(p.Break));
    }

    [Fact]
    public async Task While_a_programme_waits_for_its_next_piece_the_card_says_that_it_is_on_now()
    {
        Air(2, Noon.AddMinutes(30), Chunks(5));
        var early = await PlayAsync(20, channel: _withCards);
        Assert.All(early, p => Assert.Equal(["Title 2"], p.Card!.Entries.Select(e => e.Title)));

        // The admin puts a programme on the air that began half a minute ago. A running stream gets it from its next piece on.
        Air(3, Noon.AddSeconds(-33), Chunks(40));
        var pieces = await PlayAsync(60, channel: _withCards);

        AssertNoGapsOrOverlaps(pieces);
        var first = pieces.FindIndex(p => p.MediaId == 3);
        Assert.True(first > 0);
        // Until that piece starts, a round of the still clip is cut short, and its card names the programme as on now.
        var waiting = pieces[first - 1];
        Assert.Equal(Filler.MediaId, waiting.MediaId);
        Assert.NotNull(waiting.KeepMs);
        Assert.InRange((pieces[first].Start - waiting.End).TotalSeconds, 0, 0.001);
        Assert.Equal([("Now", "Title 3"), ("12:30", "Title 2")], waiting.Card!.Entries.Select(e => (e.When, e.Title)));
    }

    [Fact]
    public async Task With_no_programme_coming_the_still_clip_shows_its_built_in_picture()
    {
        var pieces = await PlayAsync(30, channel: _withCards);

        Assert.All(pieces, p =>
        {
            Assert.Null(p.Card);
            Assert.Equal("", p.Title);
            Assert.Matches(@"^0/\d+\.ts$", p.File);
        });
    }

    [Fact]
    public async Task A_card_names_three_programmes_at_most_and_none_that_a_stream_cannot_carry()
    {
        Air(1, Noon.AddMinutes(10), Chunks(5), codec: "av1");
        for (var i = 2; i <= 6; i++)
            Air(i, Noon.AddMinutes(10 * i), Chunks(5));

        var pieces = await PlayAsync(20, channel: _withCards);

        Assert.All(pieces, p => Assert.Equal(["Title 2", "Title 3", "Title 4"], p.Card!.Entries.Select(e => e.Title)));
    }

    [Fact]
    public async Task A_change_to_the_programme_reaches_the_card_as_fast_as_it_reaches_the_stream()
    {
        Air(1, Noon.AddMinutes(30), Chunks(5));
        var first = await PlayAsync(20, channel: _withCards);
        Assert.All(first, p => Assert.Equal(["Title 1"], p.Card!.Entries.Select(e => e.Title)));

        // The admin puts a programme in front. The rounds that are planned already keep their card.
        var changed = _time.GetUtcNow().UtcDateTime;
        Air(2, Noon.AddMinutes(10), Chunks(5));
        var later = await PlayAsync(60, channel: _withCards);

        var renewed = later.First(p => p.Card!.Entries.Count == 2);
        Assert.Equal(["Title 2", "Title 1"], renewed.Card!.Entries.Select(e => e.Title));
        Assert.InRange((renewed.Start - changed).TotalSeconds, 0, LiveChannel.Ahead.TotalSeconds + Filler.Seconds + 1);
        Assert.Equal((0, true), (renewed.Index, renewed.Break));
        Assert.All(later.SkipWhile(p => p != renewed), p => Assert.Equal(renewed.Card.Id, p.Card!.Id));
        AssertNoGapsOrOverlaps(later);
    }

    [Fact]
    public async Task A_change_of_the_channel_s_name_or_logo_makes_another_card()
    {
        Air(1, Noon.AddMinutes(30), Chunks(5));
        var first = await PlayAsync(20, channel: _withCards);

        _settings = _settings with { Name = "Other TV", LogoVersion = "abcd1234" };
        var later = await PlayAsync(60, channel: _withCards);

        Assert.Equal(("Test TV", null), (first[0].Card!.Channel, first[0].Card!.Logo));
        Assert.Equal(("Other TV", "abcd1234"), (later[^1].Card!.Channel, later[^1].Card!.Logo));
        Assert.NotEqual(first[0].Card!.Id, later[^1].Card!.Id);
    }

    [Fact]
    public async Task A_round_with_a_card_is_fetched_by_the_letters_of_its_card()
    {
        Air(1, Noon.AddMinutes(5), Chunks(5));
        var pieces = await PlayAsync(10, channel: _withCards);
        var piece = pieces[^1];

        Assert.Same(piece, _withCards.Find(Filler.MediaId, piece.Index, piece.KeepMs, piece.Card!.Id));
        // Without the letters, or with others, there is no such piece.
        Assert.Null(_withCards.Find(Filler.MediaId, piece.Index, piece.KeepMs));
        Assert.Null(_withCards.Find(Filler.MediaId, piece.Index, piece.KeepMs, "0123456789ab"));

        Assert.All(await ListAsync(_withCards), listed => Assert.Matches(@"^0/\d+(-\d+)?_[0-9a-f]{12}\.ts$", listed.File));
    }

    [Fact]
    public async Task The_card_for_a_moment_names_what_is_on_then_and_what_follows()
    {
        Air(1, Noon.AddMinutes(-5), Chunks(100));
        Air(2, Noon.AddMinutes(5), Chunks(5));

        var card = await _withCards.CardAsync(Noon, CancellationToken.None);

        Assert.Equal([("Now", "Title 1"), ("12:05", "Title 2")], card!.Entries.Select(e => (e.When, e.Title)));
        Assert.Null(await _withCards.CardAsync(Noon.AddHours(1), CancellationToken.None));
        // A channel that was given no settings has no cards.
        Assert.Null(await _channel.CardAsync(Noon, CancellationToken.None));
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
