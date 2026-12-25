using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Tv;
using Neox.Shared;

namespace Neox.Server.Pages.Admin;

public class LibraryModel(IDbContextFactory<NeoxDb> factory, Library library, TvSchedule schedule) : PageModel
{
    public record Row(int Id, int? SeriesId, string? Series, int Season, int Episode, string Title, double Duration, bool ShowInVod, string Video);

    public List<Row> Titles { get; private set; } = [];
    public ScanState Scan => library.Scan;
    public IReadOnlyList<int> Missing { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var titles = await db.Media.AsNoTracking()
            .OrderBy(m => m.Series == null).ThenBy(m => m.Series!.Name).ThenBy(m => m.Season).ThenBy(m => m.Episode).ThenBy(m => m.Title)
            .Select(m => new { m.Id, m.SeriesId, Series = m.Series!.Name, m.Season, m.Episode, m.Title, m.DurationSeconds, m.ShowInVod, m.ManifestJson })
            .ToListAsync(ct);
        Titles = titles.Select(m =>
        {
            var video = MediaManifest.Parse(m.ManifestJson).Video;
            return new Row(m.Id, m.SeriesId, m.SeriesId is null ? null : m.Series, m.Season, m.Episode, m.Title, m.DurationSeconds, m.ShowInVod,
                $"{video.CodecName} {video.Width}×{video.Height}");
        }).ToList();
        var ids = Titles.Select(t => t.Id).ToHashSet();
        Missing = Scan.Missing.Where(ids.Contains).ToList();
    }

    public IActionResult OnPostScan()
    {
        library.StartScan();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRenameAsync(int id, string name, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (name.Length == 0 || await db.Series.FindAsync([id], ct) is not { } series)
            return RedirectToPage();
        if (await db.Series.AnyAsync(s => s.Id != id && s.Name.ToLower() == name.ToLower(), ct))
        {
            TempData["Error"] = $"There already is a series called {name}. To join two series, edit the episodes of one.";
            return RedirectToPage();
        }
        series.Name = name;
        await db.SaveChangesAsync(ct);
        foreach (var episode in await db.Media.Where(m => m.SeriesId == id).Select(m => m.Id).ToListAsync(ct))
            library.Forget(episode);
        return RedirectToPage();
    }

    public Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct) => RemoveAsync([id], ct);

    public Task<IActionResult> OnPostRemoveMissingAsync(CancellationToken ct) => RemoveAsync(Scan.Missing, ct);

    private async Task<IActionResult> RemoveAsync(IReadOnlyList<int> ids, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Media.Where(m => ids.Contains(m.Id)).ExecuteDeleteAsync(ct);
        await db.Series.Where(s => !s.Episodes.Any()).ExecuteDeleteAsync(ct);
        foreach (var id in ids)
            library.Forget(id);
        await schedule.RebuildAsync(ct);
        TempData["Message"] = ids.Count == 1 ? "The title is removed." : $"{ids.Count} titles are removed.";
        return RedirectToPage();
    }
}
