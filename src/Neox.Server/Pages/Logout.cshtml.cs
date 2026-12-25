using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Services;
using Neox.Server.Storage;

namespace Neox.Server.Pages;

public class LogoutModel(ActivityGate gate) : PageModel
{
    public IActionResult OnGet() => Redirect("/");

    public async Task<IActionResult> OnPostAsync()
    {
        gate.Leave(User.UserId());
        await HttpContext.SignOutAsync();
        return Redirect("/login");
    }
}
