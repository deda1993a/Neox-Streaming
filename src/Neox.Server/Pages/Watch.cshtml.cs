using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;

namespace Neox.Server.Pages;

public class WatchModel(IDbContextFactory<NeoxDb> factory, Accounts accounts) : PageModel
{
    public Media Media { get; private set; } = null!;
    public string? NextUrl { get; private set; }
    public string? NextTitle { get; private set; }
    public bool QuickJumps { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var media = await db.Media.AsNoTracking().Include(m => m.Series).FirstOrDefaultAsync(m => m.Id == id && m.ShowInVod, ct);
        if (media is null)
            return NotFound();
        Media = media;
        if (media.SeriesId is not null)
        {
            var next = await db.Media.AsNoTracking()
                .Where(m => m.SeriesId == media.SeriesId && m.ShowInVod
                    && (m.Season > media.Season || (m.Season == media.Season && (m.Episode > media.Episode || (m.Episode == media.Episode && m.Id > media.Id)))))
                .OrderBy(m => m.Season).ThenBy(m => m.Episode).ThenBy(m => m.Id)
                .Select(m => new { m.Id, m.Title }).FirstOrDefaultAsync(ct);
            (NextUrl, NextTitle) = (next is null ? null : $"/watch/{next.Id}", next?.Title);
        }
        QuickJumps = (await accounts.GetAsync(User.UserId()))?.QuickJumps ?? false;
        return Page();
    }
}
