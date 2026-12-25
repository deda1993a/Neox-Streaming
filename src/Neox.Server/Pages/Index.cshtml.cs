using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Tv;

namespace Neox.Server.Pages;

public record Card(string Link, string Title, string Detail, int? PosterId);

public class IndexModel(IDbContextFactory<NeoxDb> factory, TvSchedule schedule, SettingsStore settings) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    public List<Card> Series { get; private set; } = [];
    public List<Card> Movies { get; private set; } = [];
    public GuideEntry? OnNow { get; private set; }

    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, settings.Get<ChannelSettings>().Zone);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Q = string.IsNullOrWhiteSpace(Q) ? null : Q.Trim();
        var pattern = Q is null ? "%" : $"%{Q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
        await using var db = await factory.CreateDbContextAsync(ct);
        var visible = db.Media.AsNoTracking().Where(m => m.ShowInVod);

        var series = await visible.Where(m => m.SeriesId != null && EF.Functions.ILike(m.Series!.Name, pattern, "\\"))
            .GroupBy(m => new { m.SeriesId, m.Series!.Name })
            .Select(g => new
            {
                g.Key.SeriesId,
                g.Key.Name,
                Count = g.Count(),
                PosterId = g.Where(m => m.Poster != null).OrderBy(m => m.Season).ThenBy(m => m.Episode).Select(m => (int?)m.Id).FirstOrDefault(),
            })
            .OrderBy(s => s.Name).ToListAsync(ct);
        Series = series.Select(s => new Card($"/series/{s.SeriesId}", s.Name, s.Count == 1 ? "1 episode" : $"{s.Count} episodes", s.PosterId)).ToList();

        var movies = await visible.Where(m => m.SeriesId == null && EF.Functions.ILike(m.Title, pattern, "\\"))
            .OrderBy(m => m.Title)
            .Select(m => new { m.Id, m.Title, m.Year, m.DurationSeconds, HasPoster = m.Poster != null }).ToListAsync(ct);
        Movies = movies.Select(m => new Card($"/watch/{m.Id}", m.Title,
            m.Year is { } year ? $"{year} · {Format.Length(m.DurationSeconds)}" : Format.Length(m.DurationSeconds), m.HasPoster ? m.Id : null)).ToList();

        OnNow = (await schedule.NowAsync(ct)).Current;
    }
}
