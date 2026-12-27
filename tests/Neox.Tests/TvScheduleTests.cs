using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Tv;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>The programme as the server keeps it in the database, a week ahead, on a clock that the test moves.</summary>
public class TvScheduleTests : IAsyncLifetime
{
    // A Monday, at noon.
    private static readonly DateTime Monday = new(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);
    private const int EveryDay = 0b111_1111;

    private readonly TestDatabase _database = new();
    private readonly FakeTime _time = new(new DateTimeOffset(Monday));
    private TvSchedule _schedule = null!;
    private Series _show = null!;
    private Media[] _episodes = [];
    private Media _film = null!;

    public async Task InitializeAsync()
    {
        if (TestDatabase.Server is null)
            return;
        await _database.InitializeAsync();
        var settings = new SettingsStore(_database.Factory);
        await settings.SaveAsync(new ChannelSettings { TimeZone = "UTC" });
        _schedule = new TvSchedule(_database.Factory, settings, _time);

        _show = new Series { Name = "My Show" };
        _episodes = Enumerable.Range(1, 3).Select(number =>
        {
            var episode = Seed.Media(Seed.Manifest($"Part {number}", series: "My Show", episode: number), $"my-show-{number}", _show);
            episode.DurationSeconds = 25 * 60;
            return episode;
        }).ToArray();
        _film = Seed.Media(Seed.Manifest("The Film"), "the-film");
        _film.DurationSeconds = 2 * 3600;
        await _database.ChangeAsync(db =>
        {
            db.Media.AddRange(_episodes);
            db.Media.Add(_film);
        });
    }

    public Task DisposeAsync() => _database.DisposeAsync();

    private Task AddAsync(params Slot[] slots) => _database.ChangeAsync(db => db.Slots.AddRange(slots));

    private Slot SeriesSlot(int hour, int days = EveryDay) => new()
    {
        Kind = SlotKind.Series, SeriesId = _show.Id, Days = days, Time = new TimeOnly(hour, 0), CountFrom = Monday.AddDays(-1),
    };

    private static DateTime At(int day, int hour, int minute = 0) => Monday.Date.AddDays(day).AddHours(hour).AddMinutes(minute);

    [DatabaseFact]
    public async Task A_series_slot_fills_the_guide_a_week_ahead_and_goes_through_the_episodes()
    {
        await AddAsync(SeriesSlot(20));
        await _schedule.RebuildAsync();

        var guide = await _schedule.GuideAsync(Monday, Monday.AddDays(7));
        Assert.Equal(Enumerable.Range(0, 7).Select(day => At(day, 20)), guide.Select(e => e.Airing.Start));
        // Three episodes, then from the start again.
        Assert.Equal(["Part 1", "Part 2", "Part 3", "Part 1", "Part 2", "Part 3", "Part 1"], guide.Select(e => e.Airing.Media.Title));
        Assert.All(guide, entry =>
        {
            Assert.Equal("My Show", entry.Airing.Media.Series!.Name);
            Assert.Equal(entry.Airing.Start.AddMinutes(25), entry.End);
            Assert.False(entry.IsCut);
            Assert.Equal("", entry.Airing.Media.ManifestJson); // The guide is read often, so it leaves the large fields out.
        });
    }

    [DatabaseFact]
    public async Task What_is_on_now_follows_the_clock()
    {
        await AddAsync(SeriesSlot(20));
        await _schedule.RebuildAsync();

        var (current, next) = await _schedule.NowAsync();
        Assert.Null(current);
        Assert.Equal(At(0, 20), next!.Airing.Start);

        _time.Set(At(0, 20, 10));
        (current, next) = await _schedule.NowAsync();
        Assert.Equal("Part 1", current!.Airing.Media.Title);
        Assert.Equal(At(1, 20), next!.Airing.Start);

        _time.Set(At(0, 20, 25));
        (current, _) = await _schedule.NowAsync();
        Assert.Null(current); // The episode has just ended, and nothing follows until tomorrow.
    }

    [DatabaseFact]
    public async Task A_programme_is_cut_off_where_the_next_slot_starts()
    {
        var today = DateOnly.FromDateTime(Monday);
        await AddAsync(
            new Slot { Kind = SlotKind.Single, MediaId = _film.Id, Date = today, Time = new TimeOnly(19, 0) },
            SeriesSlot(20, days: 1));
        await _schedule.RebuildAsync();

        var guide = await _schedule.GuideAsync(Monday, Monday.AddDays(1));
        Assert.Equal(["The Film", "Part 1"], guide.Select(e => e.Airing.Media.Title));
        Assert.True(guide[0].IsCut);
        Assert.Equal(At(0, 20), guide[0].End); // Two hours long, but the series starts on time.

        _time.Set(At(0, 19, 59));
        Assert.Equal("The Film", (await _schedule.NowAsync()).Current!.Airing.Media.Title);
        _time.Set(At(0, 20));
        Assert.Equal("Part 1", (await _schedule.NowAsync()).Current!.Airing.Media.Title);
    }

    [DatabaseFact]
    public async Task What_comes_next_is_what_is_on_and_the_programmes_after_it()
    {
        var today = DateOnly.FromDateTime(Monday);
        await AddAsync(
            new Slot { Kind = SlotKind.Single, MediaId = _film.Id, Date = today, Time = new TimeOnly(19, 0) },
            SeriesSlot(20));
        await _schedule.RebuildAsync();

        // Before anything is on: the film, and the episodes of this evening and the next.
        var coming = await _schedule.FromAsync(Monday, 3);
        Assert.Equal(["The Film", "Part 1", "Part 2"], coming.Select(e => e.Airing.Media.Title));
        Assert.Equal([At(0, 19), At(0, 20), At(1, 20)], coming.Select(e => e.Airing.Start));
        // Each one says when it ends, the last one too. The series cuts the film off.
        Assert.Equal([At(0, 20), At(0, 20, 25), At(1, 20, 25)], coming.Select(e => e.End));
        Assert.Equal("My Show", coming[1].Airing.Media.Series!.Name);

        // While a programme is on, it comes first. One that has ended is not listed.
        Assert.Equal(["The Film", "Part 1"], (await _schedule.FromAsync(At(0, 19, 30), 2)).Select(e => e.Airing.Media.Title));
        Assert.Equal(["Part 1", "Part 2"], (await _schedule.FromAsync(At(0, 20), 2)).Select(e => e.Airing.Media.Title));
        Assert.Equal(["Part 2"], (await _schedule.FromAsync(At(0, 20, 25), 1)).Select(e => e.Airing.Media.Title));
        Assert.Empty(await _schedule.FromAsync(At(0, 19, 30), 0));

        // At any moment it is what the guide says, read in a cheaper way.
        IGuide guide = new GuideOnly(_schedule);
        foreach (var at in new[] { Monday, At(0, 19), At(0, 19, 59), At(0, 20), At(0, 20, 24), At(0, 20, 25), At(1, 3), At(3, 20, 10), At(6, 23) })
        {
            var expected = (await guide.FromAsync(at, 4)).Select(e => (e.Airing.Id, e.Airing.Start, e.End)).ToList();
            Assert.Equal(expected, (await _schedule.FromAsync(at, 4)).Select(e => (e.Airing.Id, e.Airing.Start, e.End)));
            Assert.NotEmpty(expected);
        }
    }

    /// <summary>The schedule with only its guide, so that what comes next is worked out from the guide.</summary>
    private sealed class GuideOnly(TvSchedule schedule) : IGuide
    {
        public Task<List<GuideEntry>> GuideAsync(DateTime from, DateTime to, CancellationToken ct = default) => schedule.GuideAsync(from, to, ct);
    }

    [DatabaseFact]
    public async Task A_slot_with_several_episodes_shows_them_one_after_the_other()
    {
        var slot = SeriesSlot(20);
        slot.EpisodesPerAiring = 2;
        await AddAsync(slot);
        await _schedule.RebuildAsync();

        var guide = await _schedule.GuideAsync(Monday, Monday.AddDays(2));
        Assert.Equal(["Part 1", "Part 2", "Part 3", "Part 1"], guide.Select(e => e.Airing.Media.Title));
        Assert.Equal([At(0, 20), At(0, 20, 25), At(1, 20), At(1, 20, 25)], guide.Select(e => e.Airing.Start));
    }

    [DatabaseFact]
    public async Task A_repeat_slot_shows_again_what_its_slot_showed_last()
    {
        var evening = SeriesSlot(20);
        await AddAsync(evening);
        await AddAsync(new Slot { Kind = SlotKind.Repeat, RepeatOfId = evening.Id, Days = EveryDay, Time = new TimeOnly(10, 0) });
        await _schedule.RebuildAsync();

        var guide = await _schedule.GuideAsync(Monday, At(3, 0));
        // Monday evening Part 1, Tuesday morning its repeat, Tuesday evening Part 2, and so on.
        Assert.Equal(["Part 1", "Part 1", "Part 2", "Part 2", "Part 3"], guide.Select(e => e.Airing.Media.Title));
        Assert.Equal([false, true, false, true, false], guide.Select(e => e.Airing.IsRepeat));
        Assert.Equal([At(0, 20), At(1, 10), At(1, 20), At(2, 10), At(2, 20)], guide.Select(e => e.Airing.Start));
    }

    [DatabaseFact]
    public async Task The_guide_grows_as_days_pass_and_the_series_carries_on_where_it_was()
    {
        await AddAsync(SeriesSlot(20));
        await _schedule.RebuildAsync();
        Assert.Equal(8, await CountAsync()); // Eight days are written ahead.

        // The server is looked at again five days later, and then after two weeks in which nobody asked for the guide.
        _time.Set(At(5, 12));
        await _schedule.NowAsync();
        _time.Set(At(19, 12));
        var guide = await _schedule.GuideAsync(Monday, At(27, 0));

        Assert.Equal(Enumerable.Range(0, 27).Select(day => At(day, 20)), guide.Select(e => e.Airing.Start));
        var expected = Enumerable.Range(0, 27).Select(day => $"Part {day % 3 + 1}");
        Assert.Equal(expected, guide.Select(e => e.Airing.Media.Title)); // No episode skipped, none shown twice.
    }

    [DatabaseFact]
    public async Task A_new_instance_of_the_server_does_not_write_the_programme_twice()
    {
        await AddAsync(SeriesSlot(20));
        await _schedule.RebuildAsync();
        var restarted = new TvSchedule(_database.Factory, new SettingsStore(_database.Factory), _time);
        await restarted.NowAsync();
        await restarted.GuideAsync(Monday, Monday.AddDays(7));
        Assert.Equal(8, await CountAsync());
    }

    [DatabaseFact]
    public async Task Changing_a_slot_keeps_what_is_on_air_and_plans_the_rest_again()
    {
        var slot = SeriesSlot(20);
        await AddAsync(slot);
        await _schedule.RebuildAsync();

        // During Monday's episode the admin moves the slot to 22:00.
        _time.Set(At(0, 20, 10));
        await _database.ChangeAsync(db => db.Slots.Single(s => s.Id == slot.Id).Time = new TimeOnly(22, 0));
        await _schedule.RebuildAsync();

        Assert.Equal("Part 1", (await _schedule.NowAsync()).Current!.Airing.Media.Title);
        var guide = await _schedule.GuideAsync(At(0, 20), At(3, 0));
        Assert.Equal([At(0, 20), At(0, 22), At(1, 22), At(2, 22)], guide.Select(e => e.Airing.Start));
        Assert.Equal(["Part 1", "Part 2", "Part 3", "Part 1"], guide.Select(e => e.Airing.Media.Title));
    }

    [DatabaseFact]
    public async Task Removing_a_title_takes_it_off_the_programme()
    {
        await AddAsync(new Slot { Kind = SlotKind.Single, MediaId = _film.Id, Date = DateOnly.FromDateTime(Monday), Time = new TimeOnly(19, 0) });
        await _schedule.RebuildAsync();
        Assert.Equal(1, await CountAsync());

        await _database.ChangeAsync(db => db.Media.Remove(db.Media.Single(m => m.Id == _film.Id)));
        Assert.Equal(0, await CountAsync());
        Assert.Empty(await _database.ReadAsync(db => db.Slots.ToListAsync()));
    }

    private Task<int> CountAsync() => _database.ReadAsync(db => db.Airings.CountAsync());
}
