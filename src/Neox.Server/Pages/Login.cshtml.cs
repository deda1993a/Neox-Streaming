using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Services;

namespace Neox.Server.Pages;

[AllowAnonymous]
public class LoginModel(Accounts accounts) : PageModel
{
    [BindProperty] public string Name { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    public bool Failed { get; private set; }
    /// <summary>Nobody has logged in yet, and the password of the first user is in the log of the running server.</summary>
    public bool FirstPasswordInLog => accounts.FirstPasswordInLog;

    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? Redirect("/") : Page();

    public async Task<IActionResult> OnPostAsync(string? returnUrl)
    {
        if (await accounts.SignInAsync(Name, Password) is not { } principal)
        {
            Failed = true;
            return Page();
        }
        await HttpContext.SignInAsync(principal, new AuthenticationProperties { IsPersistent = true });
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
    }
}
