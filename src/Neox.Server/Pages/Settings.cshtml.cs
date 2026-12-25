using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Streaming;

namespace Neox.Server.Pages;

public class SettingsModel(Accounts accounts, Logins logins, SettingsStore settings) : PageModel
{
    public User Account { get; private set; } = null!;
    public AccessSettings Access => settings.Get<AccessSettings>();
    public string StreamAddress => $"{Request.Scheme}://{Request.Host}{Request.PathBase}/stream/{Account.StreamKey}";
    public string LoginTime => Format.Hours(Access.LoginTime.TotalHours);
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

    public async Task<IActionResult> OnPostStreamLinkAsync()
    {
        if (Access.StreamLinks)
        {
            await accounts.ChangeStreamKeyAsync(User.UserId());
            Message = "Your stream link is ready.";
        }
        return RedirectToPage(null, null, "stream");
    }

    public async Task<IActionResult> OnPostRemoveStreamLinkAsync()
    {
        await accounts.ChangeStreamKeyAsync(User.UserId(), remove: true);
        Message = "Your stream link is removed.";
        return RedirectToPage(null, null, "stream");
    }

    public async Task<IActionResult> OnPostStreamSoundAsync(StreamSound sound)
    {
        if (Enum.IsDefined(sound))
            await accounts.UpdateAsync(User.UserId(), user => user.StreamSound = sound);
        Message = "Saved.";
        return RedirectToPage(null, null, "stream");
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
        // A new password ends every login of the user, and with them the stream link. This browser gets a new login.
        await logins.EndAllAsync(user!.Id);
        await HttpContext.SignInAsync(await accounts.StartLoginAsync(user), new AuthenticationProperties { IsPersistent = true });
        Message = "The password is changed.";
        return RedirectToPage();
    }
}
