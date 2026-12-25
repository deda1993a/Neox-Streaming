using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Services;

namespace Neox.Server.Pages;

public class TvModel(SettingsStore settings, Accounts accounts) : PageModel
{
    public ChannelSettings Channel => settings.Get<ChannelSettings>();
    public bool ShowLogo { get; private set; } = true;

    public async Task OnGetAsync() => ShowLogo = (await accounts.GetAsync(User.UserId()))?.ShowTvLogo ?? true;
}
