using Neox.Server.Data;
using Neox.Server.Tv;

namespace Neox.Tests;

public class ScheduleBuilderTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private const int AllDays = 0b1111111;

    // Monday 2 March 2026, noon.
    private static readonly DateTime Start = new(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<int, IReadOnlyList<Episode>> Show = new()
    {
        [1] = [new Episode(11, 1500), new Episode(12, 1560), new Episode(13, 1440)],
    };

    private static Slot SeriesSlot(int id = 1, int episodes = 1, bool loop = true, int? startWith = null) => new()
    {
        Id = id, Kind = SlotKind.Series, SeriesId = 1, Days = AllDays, Time = new TimeOnly(20, 0),
        EpisodesPerAiring = episodes, Loop = loop, StartMediaId = startWith, CountFrom = Start.AddDays(-30),
    };

    private static List<Airing> Build(IReadOnlyCollection<Slot> slots, int days, IEnumerable<Airing>? history = null, TimeZoneInfo? zone = null) =>
        ScheduleBuilder.Build(slots, Show, new Dictionary<int, double> { [50] = 5400 }, history ?? [], Start, Start.AddDays(days), zone ?? Utc);

    [Fact]
    public void A_series_slot_shows_the_next_episode_each_day()
    {
        var airings = Build([SeriesSlot()], 3);

        Assert.Equal([11, 12, 13], airings.Select(a => a.MediaId));
        Assert.Equal([Start.AddHours(8), Start.AddHours(32), Start.AddHours(56)], airings.Select(a => a.Start));
        Assert.All(airings, a => Assert.False(a.IsRepeat));
    }

    [Fact]
    public void Several_episodes_in_one_showing_follow_each_other_without_a_gap()
    {
        var airings = Build([SeriesSlot(episodes: 2)], 2);

        Assert.Equal([11, 12, 13, 11], airings.Select(a => a.MediaId));
        Assert.Equal(airings[0].End, airings[1].Start);
        Assert.Equal(airings[0].SlotStart, airings[1].SlotStart);
        Assert.Equal(Start.AddHours(8).AddSeconds(1500), airings[1].Start);
    }

    [Fact]
    public void A_series_that_does_not_start_again_stops_after_its_last_episode()
    {
        var airings = Build([SeriesSlot(episodes: 2, loop: false)], 4);

        Assert.Equal([11, 12, 13], airings.Select(a => a.MediaId));
    }

    [Fact]
    public void A_slot_can_start_with_a_later_episode()
    {
        var airings = Build([SeriesSlot(startWith: 12)], 2);

        Assert.Equal([12, 13], airings.Select(a => a.MediaId));
    }

    [Fact]
    public void A_series_carries_on_after_what_was_shown_before()
    {
        var shown = new Airing { SlotId = 1, MediaId = 12, SlotStart = Start.AddDays(-1), Start = Start.AddDays(-1), DurationSeconds = 1560 };

        var airings = Build([SeriesSlot()], 2, [shown]);

        Assert.Equal([13, 11], airings.Select(a => a.MediaId));
    }

    [Fact]
    public void Showings_from_before_the_admin_picked_an_episode_do_not_count()
    {
        var shown = new Airing { SlotId = 1, MediaId = 12, SlotStart = Start.AddDays(-1), Start = Start.AddDays(-1), DurationSeconds = 1560 };
        var slot = SeriesSlot(startWith: 11);
        slot.CountFrom = Start;

        var airings = Build([slot], 1, [shown]);

        Assert.Equal([11], airings.Select(a => a.MediaId));
    }

    [Fact]
    public void A_single_slot_on_a_date_is_shown_once()
    {
        var slot = new Slot { Id = 2, Kind = SlotKind.Single, MediaId = 50, Date = new DateOnly(2026, 3, 4), Time = new TimeOnly(21, 30) };

        var airings = Build([slot], 7);

        var airing = Assert.Single(airings);
        Assert.Equal(new DateTime(2026, 3, 4, 21, 30, 0, DateTimeKind.Utc), airing.Start);
        Assert.Equal(5400, airing.DurationSeconds);
    }

    [Fact]
    public void A_slot_only_runs_on_its_weekdays()
    {
        // Bit 0 is Monday, bit 4 is Friday.
        var slot = SeriesSlot();
        slot.Days = 0b0010001;

        var airings = Build([slot], 7);

        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Friday], airings.Select(a => a.Start.DayOfWeek));
    }

    [Fact]
    public void A_repeat_slot_shows_again_what_its_slot_showed_last()
    {
        var repeat = new Slot { Id = 3, Kind = SlotKind.Repeat, RepeatOfId = 1, Days = AllDays, Time = new TimeOnly(9, 0) };

        var airings = Build([SeriesSlot(episodes: 2), repeat], 2);

        // Monday 20:00 episodes 1 and 2, Tuesday 09:00 the same two again, Tuesday 20:00 episodes 3 and 1, Wednesday 09:00 those again.
        Assert.Equal([11, 12, 11, 12, 13, 11, 13, 11], airings.Select(a => a.MediaId));
        Assert.Equal([false, false, true, true, false, false, true, true], airings.Select(a => a.IsRepeat));
        Assert.Equal(Start.AddHours(21), airings[2].Start);
        Assert.Equal(airings[2].End, airings[3].Start);
    }

    [Fact]
    public void A_repeat_slot_stays_empty_until_its_slot_has_shown_something()
    {
        var repeat = new Slot { Id = 3, Kind = SlotKind.Repeat, RepeatOfId = 1, Days = AllDays, Time = new TimeOnly(13, 0) };

        var airings = Build([SeriesSlot(), repeat], 1);

        // Monday 13:00 comes before the first showing at 20:00, so only that showing is on.
        Assert.Equal([11], airings.Select(a => a.MediaId));
    }

    [Fact]
    public void Slot_times_are_in_the_time_zone_of_the_channel()
    {
        var budapest = TimeZoneInfo.FindSystemTimeZoneById("Europe/Budapest");
        var slot = SeriesSlot();

        var winter = ScheduleBuilder.Occurrences(slot, new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc), budapest);
        var summer = ScheduleBuilder.Occurrences(slot, new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 7, 11, 0, 0, 0, DateTimeKind.Utc), budapest);

        Assert.Equal(new DateTime(2026, 1, 10, 19, 0, 0, DateTimeKind.Utc), Assert.Single(winter));
        Assert.Equal(new DateTime(2026, 7, 10, 18, 0, 0, DateTimeKind.Utc), Assert.Single(summer));
    }

    [Fact]
    public void A_slot_in_the_hour_that_the_clocks_skip_starts_an_hour_later()
    {
        var budapest = TimeZoneInfo.FindSystemTimeZoneById("Europe/Budapest");
        var slot = SeriesSlot();
        slot.Time = new TimeOnly(2, 30);

        // On 29 March 2026 the clocks there go from 02:00 straight to 03:00.
        var starts = ScheduleBuilder.Occurrences(slot, new DateTime(2026, 3, 28, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 29, 12, 0, 0, DateTimeKind.Utc), budapest);

        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc), Assert.Single(starts));
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, 0)]
    [InlineData(DayOfWeek.Saturday, 5)]
    [InlineData(DayOfWeek.Sunday, 6)]
    public void Weekdays_count_from_Monday(DayOfWeek day, int bit) => Assert.Equal(bit, ScheduleBuilder.DayBit(day));
}
