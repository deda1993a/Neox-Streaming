using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Shared;

namespace Neox.Server.Pages.Admin;

public class StorageModel(SettingsStore settings, OneDriveAuth auth, OneDriveConnector connector) : PageModel
{
    public StorageSettings Storage => settings.Get<StorageSettings>();
    public CacheSettings Cache => settings.Get<CacheSettings>();
    public bool Connected { get; private set; }
    public DeviceCode? Pending => connector.Pending;
    public string? ConnectError => connector.Error;

    public async Task OnGetAsync(CancellationToken ct) => Connected = await auth.IsSignedInAsync(ct);

    public async Task<IActionResult> OnPostAsync(StorageKind kind, string? clientId, string? tenant, string? directory, string? oneDriveFolder, string? localFolder, CancellationToken ct)
    {
        var folder = (oneDriveFolder ?? "").Trim().Trim('/');
        if (kind == StorageKind.Folder && !Directory.Exists(localFolder))
        {
            TempData["Error"] = "That folder doesn't exist on this server.";
            return RedirectToPage();
        }
        // An app for one organization signs in at the address of that organization, which its ID names.
        var account = tenant is "common" or "consumers" or "organizations" ? tenant : OneDriveOptions.ReadTenant(directory);
        if (kind == StorageKind.OneDrive && (account is null || tenant == "directory" && !OneDriveOptions.IsOneOrganization(account)))
        {
            TempData["Error"] = "Enter the Directory (tenant) ID of your app registration. It is on the overview page of the registration.";
            return RedirectToPage();
        }
        await settings.SaveAsync(Storage with
        {
            Kind = kind,
            ClientId = (clientId ?? "").Trim(),
            Tenant = account ?? Storage.Tenant,
            OneDriveFolder = folder.Length > 0 ? folder : Storage.OneDriveFolder,
            LocalFolder = (localFolder ?? "").Trim(),
        }, ct);
        TempData["Message"] = "Saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostConnectAsync()
    {
        try { await connector.StartAsync(); }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException)
        {
            TempData["Error"] = e.Message;
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        await connector.DisconnectAsync();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCacheAsync(double maxGigabytes, double keepHours, int chunksAhead, int quickJumpChunksAhead, int logDays, CancellationToken ct)
    {
        await settings.SaveAsync(new CacheSettings
        {
            MaxGigabytes = Math.Clamp(maxGigabytes, 0.5, 100_000),
            KeepHours = Math.Clamp(keepHours, 0.1, 720),
            ChunksAhead = Math.Clamp(chunksAhead, 0, 100),
            QuickJumpChunksAhead = Math.Clamp(quickJumpChunksAhead, 0, 1000),
            LogDays = Math.Clamp(logDays, 1, 3650),
        }, ct);
        TempData["Message"] = "Saved.";
        return RedirectToPage();
    }
}
