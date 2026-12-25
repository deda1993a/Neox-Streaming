using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Tv;

namespace Neox.Server.Pages.Admin;

public class ScheduleModel(IDbContextFactory<NeoxDb> factory, TvSchedule schedule, SettingsStore settings, TimeProvider time) : PageModel
{
    public record SlotRow(Slot Slot, string What, string When, string? Next, int? NextMediaId);
    public record EpisodeRow(int Id, int Season, int Episode, string Title);
    public record TitleRow(int Id, string Name);

    public List<SlotRow> Slots { get; private set; } = [];
    public Dictionary<int, List<EpisodeRow>> Episodes { get; private set; } = [];
    public Dictionary<int, string> SeriesNames { get; private set; } = [];
    public List<TitleRow> Titles { get; private set; } = [];

    private TimeZoneInfo Zone => settings.Get<ChannelSettings>().Zone;
    public string ZoneName => settings.Get<ChannelSettings>().ZoneForBrowsers;

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var media = await db.Media.AsNoTracking().Include(m => m.Series)
            .OrderBy(m => m.Season).ThenBy(m => m.Episode).ThenBy(m => m.Id).ToListAsync(ct);
        Episodes = media.Where(m => m.SeriesId != null).GroupBy(m => m.SeriesId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(m => new EpisodeRow(m.Id, m.Season, m.Episode, m.Title)).ToList());
        SeriesNames = media.Where(m => m.Series != null).Select(m => m.Series!).DistinctBy(s => s.Id).OrderBy(s => s.Name).ToDictionary(s => s.Id, s => s.Name);
        Titles = media.Select(m => new TitleRow(m.Id, m.FullTitle)).OrderBy(t => t.Name).ToList();

        var slots = await db.Slots.AsNoTracking().Include(s => s.Series).Include(s => s.Media!.Series).ToListAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var upcoming = (await schedule.GuideAsync(now, now.AddDays(8), ct))
            .Where(e => e.Airing.SlotId != null && e.Airing.Start > now)
            .GroupBy(e => e.Airing.SlotId!.Value).ToDictionary(g => g.Key, g => g.First().Airing);
        var byId = slots.ToDictionary(s => s.Id);
        Slots = slots.OrderBy(s => s.Date is null).ThenBy(s => s.Date).ThenBy(s => s.Time).ThenBy(s => s.Id).Select(slot => new SlotRow(
            slot, What(slot, byId), When(slot),
            upcoming.TryGetValue(slot.Id, out var next)
                ? $"{TimeZoneInfo.ConvertTimeFromUtc(next.Start, Zone):ddd d MMM HH:mm}: {next.Media.FullTitle}"
                : null,
            next?.MediaId)).ToList();
    }

    private static string When(Slot slot) =>
        $"{(slot.Date is { } date ? date.ToString("ddd d MMM yyyy") : Format.Days(slot.Days))} at {slot.Time:HH:mm}";

    private static string What(Slot slot, Dictionary<int, Slot> slots) => slot.Kind switch
    {
        SlotKind.Series => slot.Series!.Name
            + (slot.EpisodesPerAiring > 1 ? $", {slot.EpisodesPerAiring} episodes each time" : "")
            + (slot.Loop ? "" : ", stops after the last episode"),
        SlotKind.Single => slot.Media!.FullTitle,
        _ => slots.TryGetValue(slot.RepeatOfId ?? 0, out var source) ? $"Repeat of {What(source, slots)} ({When(source)})" : "Repeat",
    };

    public async Task<IActionResult> OnPostAddAsync(
        SlotKind kind, int? startMediaId, int? mediaId, int? repeatOfId, int[] days, DateOnly? date, TimeOnly? time,
        int episodes, bool loop, CancellationToken ct)
    {
        var mask = (days ?? []).Where(d => d is >= 0 and < 7).Aggregate(0, (m, d) => m | 1 << d);
        if (time is null || (date is null && mask == 0))
        {
            TempData["Error"] = "Pick the days or a date, and a start time.";
            return RedirectToPage();
        }
        var slot = new Slot { Kind = kind, Days = date is null ? mask : 0, Date = date, Time = time.Value };
        await using var db = await factory.CreateDbContextAsync(ct);
        switch (kind)
        {
            case SlotKind.Series:
                var first = await db.Media.FirstOrDefaultAsync(m => m.Id == startMediaId && m.SeriesId != null, ct);
                if (first is null)
                    return RedirectToPage();
                (slot.SeriesId, slot.StartMediaId, slot.EpisodesPerAiring, slot.Loop) = (first.SeriesId, first.Id, Math.Clamp(episodes, 1, 20), loop);
                break;
            case SlotKind.Single:
                if (!await db.Media.AnyAsync(m => m.Id == mediaId, ct))
                    return RedirectToPage();
                slot.MediaId = mediaId;
                break;
            default:
                if (!await db.Slots.AnyAsync(s => s.Id == repeatOfId && s.Kind != SlotKind.Repeat, ct))
                    return RedirectToPage();
                slot.RepeatOfId = repeatOfId;
                break;
        }
        db.Slots.Add(slot);
        await db.SaveChangesAsync(ct);
        await schedule.RebuildAsync(ct);
        TempData["Message"] = "The slot is added.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostContinueAsync(int id, int mediaId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var slot = await db.Slots.FirstOrDefaultAsync(s => s.Id == id && s.Kind == SlotKind.Series, ct);
        if (slot is null || !await db.Media.AnyAsync(m => m.Id == mediaId && m.SeriesId == slot.SeriesId, ct))
            return RedirectToPage();
        slot.StartMediaId = mediaId;
        slot.CountFrom = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        await schedule.RebuildAsync(ct);
        TempData["Message"] = "The next showing continues with that episode.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Slots.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        await schedule.RebuildAsync(ct);
        return RedirectToPage();
    }
}
