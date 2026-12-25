using Neox.Server.Data;

namespace Neox.Server.Tv;

public sealed record Episode(int MediaId, double DurationSeconds);

/// <summary>Turns the slots into programmes with exact start times. Has no side effects.</summary>
public static class ScheduleBuilder
{
    /// <param name="episodes">Episodes of each series, in order.</param>
    /// <param name="durations">Length of every title that a single slot uses.</param>
    /// <param name="history">Earlier airings, used to pick the next episode and to fill repeats.</param>
    /// <param name="after">Only slots that start later than this are filled.</param>
    public static List<Airing> Build(
        IReadOnlyCollection<Slot> slots,
        IReadOnlyDictionary<int, IReadOnlyList<Episode>> episodes,
        IReadOnlyDictionary<int, double> durations,
        IEnumerable<Airing> history,
        DateTime after, DateTime until, TimeZoneInfo zone)
    {
        // For each slot, what it showed last.
        var shown = new Dictionary<int, List<Airing>>();
        foreach (var airing in history.Where(a => a.SlotId is not null).OrderBy(a => a.Start))
            Remember(shown, airing);

        var result = new List<Airing>();
        var moments = slots
            .SelectMany(slot => Occurrences(slot, after, until, zone).Select(start => (Slot: slot, Start: start)))
            .OrderBy(o => o.Start).ThenBy(o => o.Slot.Id);

        foreach (var (slot, slotStart) in moments)
        {
            var start = slotStart;
            foreach (var item in Pick(slot, episodes, durations, shown))
            {
                var airing = new Airing
                {
                    SlotId = slot.Id,
                    MediaId = item.MediaId,
                    SlotStart = slotStart,
                    Start = start,
                    DurationSeconds = item.DurationSeconds,
                    IsRepeat = slot.Kind == SlotKind.Repeat,
                };
                result.Add(airing);
                Remember(shown, airing);
                start = airing.End;
            }
        }
        return result;
    }

    private static List<Episode> Pick(
        Slot slot,
        IReadOnlyDictionary<int, IReadOnlyList<Episode>> episodes,
        IReadOnlyDictionary<int, double> durations,
        Dictionary<int, List<Airing>> shown)
    {
        switch (slot.Kind)
        {
            case SlotKind.Single:
                return slot.MediaId is { } id && durations.TryGetValue(id, out var length) ? [new Episode(id, length)] : [];

            case SlotKind.Repeat:
                return slot.RepeatOfId is { } source && shown.TryGetValue(source, out var last)
                    ? last.Select(a => new Episode(a.MediaId, a.DurationSeconds)).ToList()
                    : [];

            default:
                if (slot.SeriesId is not { } seriesId || !episodes.TryGetValue(seriesId, out var all) || all.Count == 0)
                    return [];
                var next = 0;
                if (shown.TryGetValue(slot.Id, out var previous) && previous[^1].SlotStart >= slot.CountFrom)
                    next = IndexOf(all, previous[^1].MediaId) + 1;
                else if (slot.StartMediaId is { } first)
                    next = Math.Max(0, IndexOf(all, first));

                var picked = new List<Episode>();
                for (var i = 0; i < slot.EpisodesPerAiring; i++, next++)
                {
                    if (next >= all.Count)
                    {
                        if (!slot.Loop)
                            break;
                        next = 0;
                    }
                    picked.Add(all[next]);
                }
                return picked;
        }
    }

    private static void Remember(Dictionary<int, List<Airing>> shown, Airing airing)
    {
        if (shown.TryGetValue(airing.SlotId!.Value, out var list) && list[0].SlotStart == airing.SlotStart)
            list.Add(airing);
        else
            shown[airing.SlotId.Value] = [airing];
    }

    private static int IndexOf(IReadOnlyList<Episode> all, int mediaId)
    {
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].MediaId == mediaId)
                return i;
        }
        return -1;
    }

    /// <summary>Start times of the slot in UTC, later than <paramref name="after"/> and up to <paramref name="until"/>.</summary>
    public static IEnumerable<DateTime> Occurrences(Slot slot, DateTime after, DateTime until, TimeZoneInfo zone)
    {
        if (slot.Date is { } date)
        {
            var once = ToUtc(date, slot.Time, zone);
            return once > after && once <= until ? [once] : [];
        }
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(after, zone));
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(until, zone));
        return Enumerable.Range(0, last.DayNumber - first.DayNumber + 1)
            .Select(first.AddDays)
            .Where(day => (slot.Days >> DayBit(day.DayOfWeek) & 1) == 1)
            .Select(day => ToUtc(day, slot.Time, zone))
            .Where(start => start > after && start <= until);
    }

    /// <summary>Bit of the weekday in <see cref="Slot.Days"/>: 0 is Monday.</summary>
    public static int DayBit(DayOfWeek day) => ((int)day + 6) % 7;

    private static DateTime ToUtc(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        // On the night that the clocks go forward an hour is missing. The programme then starts an hour later.
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
