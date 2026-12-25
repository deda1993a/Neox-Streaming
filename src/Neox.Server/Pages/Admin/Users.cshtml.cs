using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Server.Streaming;

namespace Neox.Server.Pages.Admin;

public class UsersModel(
    IDbContextFactory<NeoxDb> factory, Accounts accounts, ActivityGate gate, Logins logins, SettingsStore settings, StreamUse use) : PageModel
{
    public List<User> Users { get; private set; } = [];
    public AccessSettings Access => settings.Get<AccessSettings>();

    public bool IsLoggedIn(int userId) => logins.IsLoggedIn(userId);
    public bool IsPlaying(int userId) => use.IsPlaying(userId);

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        Users = await db.Users.AsNoTracking().OrderBy(u => u.Name).ToListAsync(ct);
    }

    public async Task<IActionResult> OnPostAddAsync(string name, string password, bool admin, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (name.Length == 0 || (password ?? "").Length < Accounts.MinPasswordLength)
            TempData["Error"] = $"A user needs a name and a password of at least {Accounts.MinPasswordLength} characters.";
        else if (await db.Users.AnyAsync(u => u.Name.ToLower() == name.ToLower(), ct))
            TempData["Error"] = $"There already is a user called {name}.";
        else
        {
            var user = new User { Name = name, IsAdmin = admin };
            Accounts.SetPassword(user, password!);
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            TempData["Message"] = $"{name} can log in now.";
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync(int id, string password)
    {
        if ((password ?? "").Length < Accounts.MinPasswordLength)
            TempData["Error"] = $"The password needs at least {Accounts.MinPasswordLength} characters.";
        else if (await accounts.UpdateAsync(id, user => Accounts.SetPassword(user, password!)) is { } user)
        {
            await logins.EndAllAsync(id);
            TempData["Message"] = $"The password of {user.Name} is changed. They have to log in again.";
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAccessAsync(double hours, bool streamLinks, CancellationToken ct)
    {
        if (double.IsNaN(hours))
            return RedirectToPage();
        await settings.SaveAsync(new AccessSettings
        {
            LoginHours = Math.Clamp(hours, AccessSettings.MinLoginHours, AccessSettings.MaxLoginHours),
            StreamLinks = streamLinks,
        }, ct);
        TempData["Message"] = streamLinks ? "Saved." : "Saved. Stream links are off now, and the ones that were playing have stopped.";
        return RedirectToPage();
    }

    /// <summary>Ends every login of a user. Their stream link stops with it.</summary>
    public async Task<IActionResult> OnPostLogOutAsync(int id, CancellationToken ct)
    {
        await logins.EndAllAsync(id, ct);
        gate.Leave(id);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostStreamLinkAsync(int id, bool remove)
    {
        if (await accounts.ChangeStreamKeyAsync(id, remove) is { } user)
            TempData["Message"] = remove ? $"The stream link of {user.Name} is removed." : $"{user.Name} has a new stream link. They find it in their settings.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRoleAsync(int id, bool admin)
    {
        if (id != User.UserId())
            await accounts.UpdateAsync(id, user => user.IsAdmin = admin);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        if (id == User.UserId())
            return RedirectToPage();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(ct);
        await accounts.ChangeStreamKeyAsync(id, remove: true); // Also drops the cached copies of the user.
        await logins.EndAllAsync(id, ct);
        gate.Leave(id);
        return RedirectToPage();
    }
}
