using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Streaming;
using Neox.Server.Tv;

namespace Neox.Server.Pages.Admin;

[RequestSizeLimit(Logo.MaxBytes + 100_000)]
public class ChannelModel(SettingsStore settings, Logo logo, TvSchedule schedule, LiveChannel live, Cards cards, TimeProvider time) : PageModel
{
    public ChannelSettings Channel => settings.Get<ChannelSettings>();

    /// <summary>The card that stream links show between two programmes, as a PNG picture. Null when this machine can't draw it.</summary>
    public byte[]? Card { get; private set; }

    /// <summary>No programme is coming, so the card on the page names made-up ones.</summary>
    public bool CardIsExample { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var card = await live.CardAsync(time.GetUtcNow().UtcDateTime, ct);
        CardIsExample = card is null;
        Card = cards.Png(card ?? Streaming.Card.Example(Channel), withLogo: true);
    }

    public async Task<IActionResult> OnPostAsync(string name, string timeZone, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? "", out _))
            return RedirectToPage();
        var zoneChanged = timeZone != Channel.TimeZone;
        await settings.SaveAsync(Channel with { Name = name.Trim(), TimeZone = timeZone! }, ct);
        if (zoneChanged)
            await schedule.RebuildAsync(ct);
        TempData["Message"] = "Saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostLogoAsync(IFormFile? picture, LogoCorner corner, int opacity, CancellationToken ct)
    {
        await settings.SaveAsync(Channel with { LogoCorner = corner, LogoOpacity = Math.Clamp(opacity, 10, 100) }, ct);
        if (picture is { Length: > 0 })
        {
            using var buffer = new MemoryStream();
            if (picture.Length <= Logo.MaxBytes)
                await picture.CopyToAsync(buffer, ct);
            if (picture.Length > Logo.MaxBytes || !await logo.SaveAsync(buffer.ToArray()))
            {
                TempData["Error"] = "The logo must be a PNG, WebP, GIF or JPEG picture of at most 2 MB.";
                return RedirectToPage();
            }
        }
        TempData["Message"] = "Saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveLogoAsync()
    {
        await logo.RemoveAsync();
        TempData["Message"] = "The logo is removed.";
        return RedirectToPage();
    }
}
