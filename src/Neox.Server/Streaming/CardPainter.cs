using System.Globalization;
using System.Text;
using Neox.Server.Data;
using SkiaSharp;

namespace Neox.Server.Streaming;

/// <summary>
/// Draws the card that says what comes next, as a picture the size of HD-ready video.
/// </summary>
/// <remarks>
/// The ground is one plain colour. That is on purpose: <see cref="StillVideo"/> writes plain squares of a picture
/// in a byte each. The fonts are part of the server, so the card looks the same on every machine.
/// The logo sits where the player in the browser puts it over the picture: in its corner, at its size and its strength.
/// The text keeps clear of all four corners.
/// </remarks>
public sealed class CardPainter : IDisposable
{
    public const int Width = 1280, Height = 720;

    // The text stays between these two, which leaves the corners to the logo.
    private const float Left = 224, Right = 1056;
    private const float NameSize = 28, HeadingSize = 54, LineSize = 34, DetailSize = 24;

    private static readonly SKColor Ground = new(0x0F, 0x12, 0x18);
    private static readonly SKColor Bright = new(0xF2, 0xF4, 0xF8);
    private static readonly SKColor Muted = new(0x9A, 0xA3, 0xB2);
    private static readonly SKColor Accent = new(0x4F, 0x8C, 0xFF);

    private readonly SKTypeface _regular = Load("DejaVuSans.ttf");
    private readonly SKTypeface _bold = Load("DejaVuSans-Bold.ttf");
    private readonly Dictionary<(int Sign, bool Bold), SKTypeface?> _others = [];

    /// <summary>The card as four bytes for every point: red, green, blue, and one that is always 255. Row after row.</summary>
    public byte[] Rgba(Card card, ReadOnlySpan<byte> logo)
    {
        using var bitmap = Draw(card, logo);
        return bitmap.GetPixelSpan().ToArray();
    }

    /// <summary>The card as a PNG file.</summary>
    public byte[] Png(Card card, ReadOnlySpan<byte> logo)
    {
        using var bitmap = Draw(card, logo);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Dispose()
    {
        _regular.Dispose();
        _bold.Dispose();
        foreach (var face in _others.Values)
            face?.Dispose();
    }

    private SKBitmap Draw(Card card, ReadOnlySpan<byte> logo)
    {
        var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(Ground);
        DrawLogo(canvas, logo, card.Corner, card.Opacity);
        Text(canvas, Fit(card.Channel, Right - Left, _bold, NameSize), Left, 118, _bold, NameSize, Muted);

        // A bar, the heading, and a row for each programme: the time, the title, and a small line under the title.
        // Together they stand in the middle of the height that the channel's name leaves.
        const float bar = 6, toHeading = 74, toFirstRow = 82, rowStep = 96, toDetail = 36;
        var count = card.Entries.Count;
        var height = bar + toHeading + toFirstRow + (count - 1) * rowStep + toDetail + 8;
        var top = MathF.Round(400 - height / 2);

        using (var paint = new SKPaint { Color = Accent, IsAntialias = true })
            canvas.DrawRoundRect(SKRect.Create(Left, top, 96, bar), 3, 3, paint);
        var heading = top + bar + toHeading;
        Text(canvas, Fit(card.Heading, Right - Left, _bold, HeadingSize), Left, heading, _bold, HeadingSize, Bright);

        var times = card.Entries.Max(e => Measure(e.When, _bold, LineSize));
        var titles = MathF.Round(Left + times + 32);
        for (var i = 0; i < count; i++)
        {
            var entry = card.Entries[i];
            var line = heading + toFirstRow + i * rowStep;
            Text(canvas, entry.When, Left, line, _bold, LineSize, Accent);
            Text(canvas, Fit(entry.Title, Right - titles, _regular, LineSize), titles, line, _regular, LineSize, Bright);
            if (entry.Detail.Length > 0)
                Text(canvas, Fit(entry.Detail, Right - titles, _regular, DetailSize), titles, line + toDetail, _regular, DetailSize, Muted);
        }
        return bitmap;
    }

    /// <summary>The logo as the player's style sheet places it: 12% of the width, at most 18% of the height, 3% of the width from the edges.</summary>
    private static void DrawLogo(SKCanvas canvas, ReadOnlySpan<byte> logo, LogoCorner corner, int opacity)
    {
        if (logo.IsEmpty || opacity <= 0)
            return;
        // A file that is no picture after all leaves the card without a logo.
        using var data = SKData.CreateCopy(logo);
        using var codec = SKCodec.Create(data);
        using var picture = codec is null ? null : SKBitmap.Decode(codec);
        if (picture is null || picture.Width <= 0 || picture.Height <= 0)
            return;
        var scale = Math.Min(Width * 0.12f / picture.Width, Height * 0.18f / picture.Height);
        var (width, height) = (Math.Max(1, (int)MathF.Round(picture.Width * scale)), Math.Max(1, (int)MathF.Round(picture.Height * scale)));
        using var sized = picture.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (sized is null)
            return;
        var margin = MathF.Round(Width * 0.03f);
        var left = corner is LogoCorner.TopLeft or LogoCorner.BottomLeft ? margin : Width - margin - width;
        var top = corner is LogoCorner.TopLeft or LogoCorner.TopRight ? margin : Height - margin - height;
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(255 * Math.Min(opacity, 100) / 100.0)) };
        canvas.DrawBitmap(sized, left, top, paint);
    }

    /// <summary>Writes a text with its foot on the line at <paramref name="y"/> and returns how wide it is.</summary>
    private float Text(SKCanvas? canvas, string text, float x, float y, SKTypeface face, float size, SKColor colour)
    {
        using var paint = new SKPaint { Color = colour, IsAntialias = true };
        var width = 0f;
        foreach (var (part, partFace) in Parts(text, face))
        {
            using var font = new SKFont(partFace, size) { Edging = SKFontEdging.Antialias, Subpixel = true, Hinting = SKFontHinting.None, LinearMetrics = true };
            canvas?.DrawText(part, x + width, y, SKTextAlign.Left, font, paint);
            width += font.MeasureText(part);
        }
        return width;
    }

    private float Measure(string text, SKTypeface face, float size) => Text(null, text, 0, 0, face, size, default);

    /// <summary>The text, or as much of it as fits the width, with three dots in one sign at the end.</summary>
    private string Fit(string text, float width, SKTypeface face, float size)
    {
        if (Measure(text, face, size) <= width)
            return text;
        // Letters that are written with several signs, such as some accents, stay whole.
        var starts = StringInfo.ParseCombiningCharacters(text);
        var (fits, tooLong) = (0, starts.Length);
        while (tooLong - fits > 1)
        {
            var middle = (fits + tooLong) / 2;
            if (Measure(text[..starts[middle]].TrimEnd() + "…", face, size) <= width)
                fits = middle;
            else
                tooLong = middle;
        }
        return text[..starts[fits]].TrimEnd() + "…";
    }

    /// <summary>
    /// Cuts a text where the font changes. The card's own font has the letters of Europe and many more.
    /// For a sign it lacks, the machine is asked for a font that has it. Where there is none, the sign shows as a box.
    /// </summary>
    private IEnumerable<(string Text, SKTypeface Face)> Parts(string text, SKTypeface face)
    {
        var part = new StringBuilder();
        var current = face;
        foreach (var sign in text.EnumerateRunes())
        {
            var needed = face.GetGlyph(sign.Value) != 0 ? face : Other(sign.Value, face) ?? face;
            if (needed != current && part.Length > 0)
            {
                yield return (part.ToString(), current);
                part.Clear();
            }
            current = needed;
            part.Append(sign.ToString());
        }
        if (part.Length > 0)
            yield return (part.ToString(), current);
    }

    private SKTypeface? Other(int sign, SKTypeface face)
    {
        var bold = face == _bold;
        if (_others.TryGetValue((sign, bold), out var known))
            return known;
        SKTypeface? found = null;
        try
        {
            found = SKFontManager.Default.MatchCharacter(null, bold ? SKFontStyle.Bold : SKFontStyle.Normal, null, sign);
        }
        catch (Exception)
        {
            // This machine hands out no fonts.
        }
        if (_others.Count < 4096)
            _others[(sign, bold)] = found;
        return found;
    }

    private static SKTypeface Load(string name)
    {
        using var stream = typeof(CardPainter).Assembly.GetManifestResourceStream($"Card.{name}")
            ?? throw new InvalidOperationException($"The server was built without {name}.");
        using var data = SKData.Create(stream);
        return SKTypeface.FromData(data) ?? throw new InvalidOperationException($"{name} is not a font that the server can read.");
    }
}
