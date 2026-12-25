using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;

namespace Neox.Server.Pages.Admin;

public class UsersModel(IDbContextFactory<NeoxDb> factory, Accounts accounts, ActivityGate gate) : PageModel
{
    public List<User> Users { get; private set; } = [];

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
            TempData["Message"] = $"The password of {user.Name} is changed. They have to log in again.";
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
        await accounts.UpdateAsync(id, _ => { }); // Drops the cached copy, which ends their login.
        gate.Leave(id);
        return RedirectToPage();
    }
}
