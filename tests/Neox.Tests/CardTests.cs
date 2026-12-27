using System.Buffers.Binary;
using Neox.Server.Data;
using Neox.Server.Streaming;
using Neox.Server.Tv;

namespace Neox.Tests;

/// <summary>What the card between two programmes says.</summary>
public class CardTests
{
    // A Monday evening in Budapest, where it is an hour later than UTC in winter.
    private static readonly DateTime Now = new(2026, 3, 2, 18, 0, 0, DateTimeKind.Utc);
    private static readonly ChannelSettings Channel = new() { Name = "Test TV", TimeZone = "Europe/Budapest" };

    private static GuideEntry Programme(DateTime start, string title, string? series = null, int season = 0, int episode = 0, int? year = null, bool repeat = false)
    {
        var media = new Media
        {
            Key = "key", Folder = "folder", Title = title, ManifestJson = "", Year = year,
            Series = series is null ? null : new Series { Name = series }, Season = season, Episode = episode,
        };
        var airing = new Airing { Media = media, Start = start, SlotStart = start, DurationSeconds = 1500, IsRepeat = repeat };
        return new GuideEntry(airing, airing.End);
    }

    [Fact]
    public void Times_are_those_of_the_channel_s_time_zone_with_the_day_in_front_when_it_is_not_today()
    {
        var card = Card.Make(Channel,
        [
            Programme(Now.AddMinutes(90), "Tonight"),            // 20:30 in Budapest.
            Programme(Now.AddHours(5.5), "After midnight"),      // 23:30 in UTC is half past midnight there: tomorrow.
            Programme(Now.AddDays(6).AddHours(-11), "On Sunday"),
        ], Now)!;

        Assert.Equal(["20:30", "Tue 00:30", "Sun 08:00"], card.Entries.Select(e => e.When));

        // A week from today has the same name as today, so from then on the card gives the date.
        var far = Card.Make(Channel, [Programme(Now.AddDays(7).AddHours(-11), "Next Monday"), Programme(Now.AddDays(8), "Later")], Now)!;
        Assert.Equal(["9 Mar 08:00", "10 Mar 19:00"], far.Entries.Select(e => e.When));
    }

    [Fact]
    public void A_programme_that_is_under_way_is_on_now()
    {
        var card = Card.Make(Channel, [Programme(Now.AddMinutes(-10), "Running"), Programme(Now.AddMinutes(20), "Next")], Now)!;

        Assert.Equal(["Now", "19:20"], card.Entries.Select(e => e.When));
    }

    [Fact]
    public void An_episode_is_named_by_its_series_with_its_number_and_title_below()
    {
        var card = Card.Make(Channel,
        [
            Programme(Now.AddHours(1), "A Bum Steer for Scooby", series: "The Scooby-Doo Show", season: 1, episode: 2),
            Programme(Now.AddHours(2), "Blade Runner", year: 1982, repeat: true),
            Programme(Now.AddHours(3), "A film without a year"),
        ], Now)!;

        Assert.Equal(
            [("The Scooby-Doo Show", "S01E02 · A Bum Steer for Scooby"), ("Blade Runner", "1982 · Repeat"), ("A film without a year", "")],
            card.Entries.Select(e => (e.Title, e.Detail)));
        Assert.Equal(("Test TV", "Coming up next"), (card.Channel, card.Heading));
    }

    [Fact]
    public void A_card_names_three_programmes_at_most_and_there_is_none_when_nothing_is_coming()
    {
        var five = Enumerable.Range(1, 5).Select(i => Programme(Now.AddHours(i), $"Title {i}")).ToList();

        Assert.Equal(["Title 1", "Title 2", "Title 3"], Card.Make(Channel, five, Now)!.Entries.Select(e => e.Title));
        Assert.Null(Card.Make(Channel, [], Now));
    }

    [Fact]
    public void Names_come_out_as_one_line()
    {
        var card = Card.Make(Channel with { Name = " Test\tTV\n" }, [Programme(Now.AddHours(1), "Two\r\nlines", series: "A\u0007series", season: 1, episode: 1)], Now)!;

        Assert.Equal(("TestTV", "Aseries", "S01E01 · Twolines"), (card.Channel, card.Entries[0].Title, card.Entries[0].Detail));
    }

    [Fact]
    public void The_letters_of_a_card_stand_for_everything_on_it()
    {
        Card Of(ChannelSettings channel, string title = "Title", double hours = 1) => Card.Make(channel, [Programme(Now.AddHours(hours), title)], Now)!;
        var card = Of(Channel);

        Assert.Matches("^[0-9a-f]{12}$", card.Id);
        Assert.Equal(card.Id, Of(Channel).Id);
        string[] others =
        [
            Of(Channel, title: "Other").Id,
            Of(Channel, hours: 2).Id,
            Of(Channel with { Name = "Other TV" }).Id,
            Of(Channel with { LogoVersion = "11112222" }).Id,
            Of(Channel with { LogoVersion = "33334444" }).Id,
            Of(Channel with { LogoVersion = "11112222", LogoCorner = LogoCorner.BottomLeft }).Id,
            Of(Channel with { LogoVersion = "11112222", LogoOpacity = 40 }).Id,
        ];
        Assert.DoesNotContain(card.Id, others);
        Assert.Equal(others.Length, others.Distinct().Count());
    }
}

/// <summary>The picture of the card, drawn by the drawing library that the server brings along.</summary>
public class CardPainterTests : IDisposable
{
    private const int Width = CardPainter.Width, Height = CardPainter.Height;
    private static readonly (byte R, byte G, byte B) Ground = (15, 18, 24);

    // Two pictures of one colour each: a red one twice as wide as high, and a green one twice as high as wide.
    private static readonly byte[] WideRedLogo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAADklEQVR42mP4z8DwH4QBEfcD/f6tu5kAAAAASUVORK5CYII=");
    private static readonly byte[] TallGreenLogo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAACCAYAAACZgbYnAAAADklEQVR42mNg+A+EIAIAEfgD/fjMLckAAAAASUVORK5CYII=");

    private readonly CardPainter _painter = new();

    public void Dispose() => _painter.Dispose();

    private static Card Full(LogoCorner corner = LogoCorner.TopRight, int opacity = 100, string? logo = "v1") => new("Test TV", Card.ComingUp,
    [
        new CardEntry("20:30", "The Scooby-Doo Show", "S01E02 · A Bum Steer for Scooby"),
        new CardEntry("21:00", "Árvíztűrő tükörfúrógép", "1994 · Repeat"),
        new CardEntry("Sat 08:00", "Morning Cartoons", ""),
    ], logo, corner, opacity);

    private static (byte R, byte G, byte B) At(byte[] rgba, int x, int y) => (rgba[(y * Width + x) * 4], rgba[(y * Width + x) * 4 + 1], rgba[(y * Width + x) * 4 + 2]);

    /// <summary>The smallest box around everything in an area that is not plain ground. Null when the area is plain.</summary>
    private static (int Left, int Top, int Right, int Bottom)? Drawn(byte[] rgba, int left = 0, int top = 0, int right = Width, int bottom = Height)
    {
        (int Left, int Top, int Right, int Bottom)? box = null;
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                if (At(rgba, x, y) == Ground)
                    continue;
                box = box is { } b ? (Math.Min(b.Left, x), Math.Min(b.Top, y), Math.Max(b.Right, x), Math.Max(b.Bottom, y)) : (x, y, x, y);
            }
        }
        return box;
    }

    [Fact]
    public void The_card_is_text_on_a_plain_ground_that_keeps_clear_of_the_edges_and_the_corners()
    {
        var rgba = _painter.Rgba(Full(), []);

        Assert.Equal(Width * Height * 4, rgba.Length);
        for (var i = 3; i < rgba.Length; i += 4)
            Assert.Equal(255, rgba[i]);
        var box = Drawn(rgba)!.Value;
        // The text stays in the middle two thirds of the width. A corner logo is at most 192 points wide and 168 high.
        Assert.InRange(box.Left, 220, 232);
        Assert.InRange(box.Right, 700, 1060);
        Assert.InRange(box.Top, 80, 130);
        Assert.InRange(box.Bottom, 480, 620);
        // The bar over the heading has the accent colour, and the heading is bright.
        var points = Enumerable.Range(0, Width * Height).Select(i => At(rgba, i % Width, i / Width)).ToHashSet();
        Assert.Contains(((byte)0x4F, (byte)0x8C, (byte)0xFF), points);
        Assert.Contains(((byte)0xF2, (byte)0xF4, (byte)0xF8), points);
    }

    [Fact]
    public void Text_that_is_too_long_ends_in_dots_before_the_edge()
    {
        var longText = string.Join(' ', Enumerable.Repeat("A very long title that does not end", 8));
        var card = new Card(longText, longText, [new CardEntry("Sat 08:00", longText, longText), new CardEntry("9 Mar 08:00", longText, longText)], null, LogoCorner.TopRight, 100);

        var box = Drawn(_painter.Rgba(card, []))!.Value;

        Assert.InRange(box.Left, 220, 232);
        Assert.InRange(box.Right, 1000, 1060);
    }

    [Fact]
    public void A_card_draws_with_one_programme_and_with_signs_that_its_font_does_not_have()
    {
        var card = new Card("テレビ", Card.ComingUp, [new CardEntry("Now", "日本語のタイトル 😀 עברית", "")], null, LogoCorner.TopRight, 100);

        var box = Drawn(_painter.Rgba(card, []))!.Value;

        Assert.InRange(box.Right, 300, 1060);
    }

    [Theory]
    [InlineData(LogoCorner.TopRight, 1088, 38, 1242, 115)]
    [InlineData(LogoCorner.TopLeft, 38, 38, 192, 115)]
    [InlineData(LogoCorner.BottomRight, 1088, 605, 1242, 682)]
    [InlineData(LogoCorner.BottomLeft, 38, 605, 192, 682)]
    public void The_logo_sits_in_its_corner_as_in_the_player_of_the_browser(LogoCorner corner, int left, int top, int right, int bottom)
    {
        // The player gives a logo 12% of the width, which is 154 points here, and keeps 3% of the width free around it.
        var rgba = _painter.Rgba(Full(corner), WideRedLogo);

        var away = corner is LogoCorner.TopLeft or LogoCorner.BottomLeft ? Drawn(rgba, right: 200) : Drawn(rgba, left: 1080);
        Assert.Equal((left, top, right - 1, bottom - 1), away);
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(rgba, (left + right) / 2, (top + bottom) / 2));
    }

    [Fact]
    public void A_tall_logo_gets_18_percent_of_the_height_at_most_and_shows_through_as_much_as_the_admin_set()
    {
        var rgba = _painter.Rgba(Full(LogoCorner.BottomLeft, opacity: 50), TallGreenLogo);

        // 130 points high, half as wide, 38 points from the left and from the bottom.
        Assert.Equal((38, 552, 102, 681), Drawn(rgba, right: 200));
        var (r, g, b) = At(rgba, 70, 617);
        // Half green, half ground.
        Assert.InRange(r, 6, 9);
        Assert.InRange(g, 135, 139);
        Assert.InRange(b, 11, 13);
    }

    [Fact]
    public void Without_a_logo_or_with_a_file_that_is_no_picture_the_corners_stay_plain()
    {
        foreach (var logo in new[] { Array.Empty<byte>(), "not a picture"u8.ToArray() })
        {
            var rgba = _painter.Rgba(Full(), logo);

            Assert.Null(Drawn(rgba, right: 200));
            Assert.Null(Drawn(rgba, left: 1080));
        }
    }

    [Fact]
    public void The_same_card_is_the_same_picture_and_another_card_another()
    {
        var first = _painter.Rgba(Full(), WideRedLogo);

        Assert.Equal(first, _painter.Rgba(Full(), WideRedLogo));
        Assert.NotEqual(first, _painter.Rgba(Full(), []));
        Assert.NotEqual(first, _painter.Rgba(new Card("Test TV", Card.ComingUp, [new CardEntry("20:31", "The Scooby-Doo Show", "")], "v1", LogoCorner.TopRight, 100), WideRedLogo));
    }

    [Fact]
    public void As_video_a_full_card_stays_small()
    {
        var picture = StillPicture.FromRgba(_painter.Rgba(Full(), WideRedLogo), Width, Height);

        var key = StillVideo.KeyPicture(picture);

        // A picture of this size written out in full takes 1,350 KB. A round of the still clip lasts 6.4 seconds.
        Assert.InRange(key.Length, 20_000, 300_000);
    }

    [Fact]
    public void The_card_also_comes_as_a_png_picture()
    {
        var png = _painter.Png(Full(), WideRedLogo);

        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        Assert.Equal((Width, Height), (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))));
    }
}
