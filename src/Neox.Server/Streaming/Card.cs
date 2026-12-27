using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Neox.Server.Data;
using Neox.Server.Tv;

namespace Neox.Server.Streaming;

/// <summary>One programme on the card that says what comes next.</summary>
/// <param name="When">When it starts, as the card shows it: "20:30", "Sat 08:00", or "Now" for a programme that is under way.</param>
/// <param name="Title">The name of the series, or the title.</param>
/// <param name="Detail">The small line under the title, such as "S01E02 · The episode's title". Empty when there is nothing to say.</param>
public sealed record CardEntry(string When, string Title, string Detail);

/// <summary>
/// What the channel shows between two programmes: its name, its logo, and the programmes that come next.
/// </summary>
/// <param name="logo">The version of the logo, which changes with every upload. Null when the channel has no logo.</param>
public sealed class Card(string channel, string heading, IReadOnlyList<CardEntry> entries, string? logo, LogoCorner corner, int opacity)
{
    /// <summary>How many programmes a card names at most.</summary>
    public const int MaxEntries = 3;

    public const string ComingUp = "Coming up next";

    public string Channel { get; } = channel;
    public string Heading { get; } = heading;
    public IReadOnlyList<CardEntry> Entries { get; } = entries;
    public string? Logo { get; } = logo;
    public LogoCorner Corner { get; } = corner;
    public int Opacity { get; } = opacity;

    /// <summary>Stands for everything the card says and shows: two cards with the same letters here look the same.</summary>
    public string Id { get; } = MakeId(channel, heading, entries, logo, corner, opacity);

    /// <summary>The card for one moment. Null when no programme is coming.</summary>
    /// <param name="upcoming">The programmes from that moment on, in order. The first may be under way.</param>
    /// <param name="at">The moment, in UTC. It decides which of the programmes are today.</param>
    public static Card? Make(ChannelSettings channel, IEnumerable<GuideEntry> upcoming, DateTime at)
    {
        var zone = channel.Zone;
        var now = TimeZoneInfo.ConvertTimeFromUtc(at, zone);
        var entries = upcoming.Take(MaxEntries).Select(entry =>
        {
            var (title, detail) = Lines(entry);
            return new CardEntry(When(entry.Airing.Start, at, now, zone), title, detail);
        }).ToList();
        return entries.Count == 0 ? null : For(channel, entries);
    }

    /// <summary>A card with programmes that don't exist. It shows what a card looks like while nothing is planned.</summary>
    public static Card Example(ChannelSettings channel) => For(channel,
    [
        new CardEntry("20:00", "A series", "S01E01 · The first episode"),
        new CardEntry("20:30", "A series", "S01E02 · The second episode"),
        new CardEntry("21:00", "A film", "1999 · Repeat"),
    ]);

    private static Card For(ChannelSettings channel, IReadOnlyList<CardEntry> entries) =>
        new(LiveChannel.OneLine(channel.Name).Trim(), ComingUp, entries, channel.LogoVersion, channel.LogoCorner, Math.Clamp(channel.LogoOpacity, 0, 100));

    /// <summary>The two lines that name a programme: its series or title, and what there is to say besides.</summary>
    public static (string Title, string Detail) Lines(GuideEntry entry)
    {
        var media = entry.Airing.Media;
        var details = new List<string>();
        if (media.Series is not null)
        {
            details.Add($"S{media.Season:D2}E{media.Episode:D2}");
            details.Add(media.Title);
        }
        else if (media.Year is { } year)
        {
            details.Add(year.ToString(CultureInfo.InvariantCulture));
        }
        if (entry.Airing.IsRepeat)
            details.Add("Repeat");
        return (LiveChannel.OneLine(media.Series?.Name ?? media.Title).Trim(),
            string.Join(" · ", details.Select(d => LiveChannel.OneLine(d).Trim()).Where(d => d.Length > 0)));
    }

    private static string When(DateTime start, DateTime at, DateTime now, TimeZoneInfo zone)
    {
        if (start <= at)
            return "Now";
        var local = TimeZoneInfo.ConvertTimeFromUtc(start, zone);
        var days = (local.Date - now.Date).Days;
        var format = days <= 0 ? "HH:mm" : days < 7 ? "ddd HH:mm" : "d MMM HH:mm";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string MakeId(string channel, string heading, IReadOnlyList<CardEntry> entries, string? logo, LogoCorner corner, int opacity)
    {
        // A sign that no text holds keeps the parts apart.
        var text = new StringBuilder();
        text.Append(channel).Append('\u001f').Append(heading).Append('\u001f').Append(logo).Append('\u001f')
            .Append((int)corner).Append('\u001f').Append(opacity);
        foreach (var entry in entries)
            text.Append('\u001e').Append(entry.When).Append('\u001f').Append(entry.Title).Append('\u001f').Append(entry.Detail);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 6));
    }
}
