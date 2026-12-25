using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Tv;

namespace Neox.Server.Pages;

public class GuideModel(TvSchedule schedule, SettingsStore settings, TimeProvider time) : PageModel
{
    [BindProperty(SupportsGet = true)] public DateOnly? Day { get; set; }
    public DateOnly Today { get; private set; }
    public DateTime Now { get; private set; }
    public List<DateOnly> Days { get; private set; } = [];
    public List<GuideEntry> Entries { get; private set; } = [];

    private TimeZoneInfo Zone => settings.Get<ChannelSettings>().Zone;

    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Zone);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Now = time.GetUtcNow().UtcDateTime;
        Today = DateOnly.FromDateTime(Local(Now));
        Days = Enumerable.Range(0, 7).Select(Today.AddDays).ToList();
        if (Day is null || !Days.Contains(Day.Value))
            Day = Today;

        var from = ToUtc(Day.Value);
        var entries = await schedule.GuideAsync(from, ToUtc(Day.Value.AddDays(1)), ct);
        // A programme that began yesterday belongs to yesterday's list, unless it is still on.
        Entries = entries.Where(e => e.Airing.Start >= from || (Day == Today && e.End > Now)).ToList();
    }

    private DateTime ToUtc(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(Zone.IsInvalidTime(midnight) ? midnight.AddHours(1) : midnight, Zone);
    }
}
