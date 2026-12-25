using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Services;

namespace Neox.Server.Pages;

public class SettingsModel(Accounts accounts) : PageModel
{
    public User Account { get; private set; } = null!;
    [TempData] public string? Message { get; set; }
    public string? PasswordError { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await accounts.GetAsync(User.UserId()) is not { } account)
            return Redirect("/login");
        Account = account;
        return Page();
    }

    public async Task<IActionResult> OnPostPreferencesAsync(bool quickJumps, bool showTvLogo)
    {
        await accounts.UpdateAsync(User.UserId(), user => (user.QuickJumps, user.ShowTvLogo) = (quickJumps, showTvLogo));
        Message = "Saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync(string current, string password)
    {
        var wrong = false;
        var tooShort = (password ?? "").Length < Accounts.MinPasswordLength;
        var user = tooShort ? null : await accounts.UpdateAsync(User.UserId(), user =>
        {
            wrong = !Accounts.CheckPassword(user, current ?? "");
            if (!wrong)
                Accounts.SetPassword(user, password!);
        });
        if (tooShort || wrong)
        {
            PasswordError = tooShort ? $"The new password needs at least {Accounts.MinPasswordLength} characters." : "The current password is wrong.";
            return await OnGetAsync();
        }
        // The change ended every login of the user. This one is renewed.
        await HttpContext.SignInAsync(Accounts.Principal(user!), new AuthenticationProperties { IsPersistent = true });
        Message = "The password is changed.";
        return RedirectToPage();
    }
}
