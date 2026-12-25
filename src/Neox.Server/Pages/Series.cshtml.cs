using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;

namespace Neox.Server.Pages;

public class SeriesModel(IDbContextFactory<NeoxDb> factory) : PageModel
{
    public record Item(int Id, int Season, int Episode, string Title, double DurationSeconds);

    public string Name { get; private set; } = "";
    public List<IGrouping<int, Item>> Seasons { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var episodes = await db.Media.AsNoTracking().Where(m => m.SeriesId == id && m.ShowInVod)
            .OrderBy(m => m.Season).ThenBy(m => m.Episode).ThenBy(m => m.Id)
            .Select(m => new { m.Series!.Name, Item = new Item(m.Id, m.Season, m.Episode, m.Title, m.DurationSeconds) }).ToListAsync(ct);
        if (episodes.Count == 0)
            return NotFound();
        Name = episodes[0].Name;
        Seasons = episodes.Select(e => e.Item).GroupBy(e => e.Season).ToList();
        return Page();
    }
}
