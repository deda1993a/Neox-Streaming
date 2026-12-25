using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Services;
using Neox.Server.Storage;

namespace Neox.Server.Pages;

public class LogoutModel(ActivityGate gate, Logins logins) : PageModel
{
    public IActionResult OnGet() => Redirect("/");

    public async Task<IActionResult> OnPostAsync()
    {
        // Logging out is the switch for everything the server does for a user: it ends their login on every browser,
        // and with it their stream link and the downloads that were running for them.
        await logins.EndAllAsync(User.UserId());
        gate.Leave(User.UserId());
        await HttpContext.SignOutAsync();
        return Redirect("/login");
    }
}
