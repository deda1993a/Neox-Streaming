using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;

namespace Neox.Server.Pages.Admin;

public class DownloadsModel(IDbContextFactory<NeoxDb> factory, SettingsStore settings) : PageModel
{
    private const int PageSize = 200;

    [BindProperty(SupportsGet = true)] public bool Errors { get; set; }
    [BindProperty(SupportsGet = true)] public long? Before { get; set; }
    public List<DownloadLog> Rows { get; private set; } = [];
    public long? Older { get; private set; }

    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, settings.Get<ChannelSettings>().Zone);

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        Rows = await db.Downloads.AsNoTracking()
            .Where(d => (!Errors || d.Error != null) && (Before == null || d.Id < Before))
            .OrderByDescending(d => d.Id).Take(PageSize + 1).ToListAsync(ct);
        if (Rows.Count > PageSize)
        {
            Rows.RemoveAt(PageSize);
            Older = Rows[^1].Id;
        }
    }
}
