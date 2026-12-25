using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Server.Streaming;
using Neox.Shared;

namespace Neox.Server.Pages.Admin;

public class IndexModel(
    IDbContextFactory<NeoxDb> factory, ActivityGate gate, ChunkStore store, SettingsStore settings, OneDriveAuth auth,
    Logins logins, StreamUse use) : PageModel
{
    public int Online { get; private set; }
    public int LoggedIn { get; private set; }
    public int Streams { get; private set; }
    public int Titles { get; private set; }
    public int Chunks { get; private set; }
    public long ChunkBytes { get; private set; }
    public int DownloadCount { get; private set; }
    public long DownloadBytes { get; private set; }
    public int DownloadErrors { get; private set; }
    public string StorageState { get; private set; } = "";
    public CacheSettings Cache => settings.Get<CacheSettings>();

    public async Task OnGetAsync(CancellationToken ct)
    {
        (Online, LoggedIn, Streams) = (gate.OnlineCount, logins.UserCount, use.PlayingCount);
        (Chunks, ChunkBytes) = (store.Count, store.TotalBytes);
        await using var db = await factory.CreateDbContextAsync(ct);
        Titles = await db.Media.CountAsync(ct);
        var since = DateTime.UtcNow.AddDays(-1);
        var downloads = await db.Downloads.Where(d => d.At >= since).GroupBy(d => d.Error != null)
            .Select(g => new { Failed = g.Key, Count = g.Count(), Bytes = g.Sum(d => d.Bytes) }).ToListAsync(ct);
        DownloadCount = downloads.Where(d => !d.Failed).Sum(d => d.Count);
        DownloadBytes = downloads.Where(d => !d.Failed).Sum(d => d.Bytes);
        DownloadErrors = downloads.Where(d => d.Failed).Sum(d => d.Count);

        var storage = settings.Get<StorageSettings>();
        StorageState = storage.Kind == StorageKind.Folder
            ? $"Folder {storage.LocalFolder}"
            : await auth.IsSignedInAsync(ct) ? $"OneDrive, folder {storage.OneDriveFolder}" : "OneDrive is not connected yet";
    }

    public IActionResult OnPostEmpty()
    {
        store.Clear();
        TempData["Message"] = "The chunks are deleted. They are downloaded again when somebody watches.";
        return RedirectToPage();
    }
}
