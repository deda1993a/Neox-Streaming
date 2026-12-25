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
        // Ending the login also stops the user's stream link, unless they are still logged in on another browser.
        if (Accounts.LoginId(User) is { } login)
            await logins.EndAsync(login);
        if (!logins.IsLoggedIn(User.UserId()))
            gate.Leave(User.UserId());
        await HttpContext.SignOutAsync();
        return Redirect("/login");
    }
}
