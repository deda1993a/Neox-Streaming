using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Tv;

namespace Neox.Server.Pages.Admin;

public class TitleModel(IDbContextFactory<NeoxDb> factory, Library library, TvSchedule schedule) : PageModel
{
    public class Form
    {
        public string Title { get; set; } = "";
        public string? Description { get; set; }
        public int? Year { get; set; }
        public string? Series { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
        public bool ShowInVod { get; set; }
    }

    [BindProperty] public Form Input { get; set; } = new();
    public List<string> SeriesNames { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Media.AsNoTracking().Include(m => m.Series).FirstOrDefaultAsync(m => m.Id == id, ct) is not { } media)
            return NotFound();
        Input = new Form
        {
            Title = media.Title,
            Description = media.Description,
            Year = media.Year,
            Series = media.Series?.Name,
            Season = media.Season,
            Episode = media.Episode,
            ShowInVod = media.ShowInVod,
        };
        SeriesNames = await db.Series.OrderBy(s => s.Name).Select(s => s.Name).ToListAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Media.FirstOrDefaultAsync(m => m.Id == id, ct) is not { } media)
            return NotFound();
        if (string.IsNullOrWhiteSpace(Input.Title))
            return RedirectToPage(new { id });

        var name = Input.Series?.Trim();
        media.Title = Input.Title.Trim();
        media.Description = string.IsNullOrWhiteSpace(Input.Description) ? null : Input.Description.Trim();
        media.Year = Input.Year;
        media.Season = Input.Season;
        media.Episode = Input.Episode;
        media.ShowInVod = Input.ShowInVod;
        media.Series = string.IsNullOrEmpty(name)
            ? null
            : await db.Series.FirstOrDefaultAsync(s => s.Name.ToLower() == name.ToLower(), ct) ?? new Series { Name = name };
        if (media.Series is null)
            media.SeriesId = null;
        await db.SaveChangesAsync(ct);
        await db.Series.Where(s => !s.Episodes.Any()).ExecuteDeleteAsync(ct);

        library.Forget(id);
        await schedule.RebuildAsync(ct);
        TempData["Message"] = "Saved.";
        return Redirect("/admin/library");
    }
}
