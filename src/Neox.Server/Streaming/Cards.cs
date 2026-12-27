using Neox.Server.Services;

namespace Neox.Server.Streaming;

/// <summary>
/// Makes the card that says what comes next into what the server sends: a clip for stream links, a picture for the admin.
/// </summary>
/// <remarks>
/// A card is drawn and made into video once, which takes a few hundredths of a second, and then kept:
/// every round between two programmes shows the same card, and so does every viewer.
/// Only a handful are kept, since a new card comes with every break in the programme.
/// Viewers who turned the channel logo off get the card without it.
/// </remarks>
public sealed class Cards(Filler filler, Logo logo, ILogger<Cards> logger) : IDisposable
{
    private const int Kept = 8;
    private readonly Lock _lock = new();
    private readonly List<(string Key, TsVideo Video)> _clips = [];
    private CardPainter? _painter;
    private bool _cannotDraw;
    private string? _failed;

    /// <summary>
    /// The clip of the card. Null when the card can't be drawn on this machine:
    /// the built-in picture that says that nothing is on is sent then.
    /// </summary>
    public TsVideo? Video(Card card, bool withLogo)
    {
        withLogo &= card.Logo is not null;
        var key = card.Id + (withLogo ? "+" : "-");
        lock (_lock)
        {
            var at = _clips.FindIndex(c => c.Key == key);
            if (at >= 0)
            {
                // The one that was asked for last stays longest.
                var found = _clips[at];
                _clips.RemoveAt(at);
                _clips.Add(found);
                return found.Video;
            }
            if (Draw(card, withLogo, painter => painter.Rgba(card, LogoFor(withLogo))) is not { } rgba)
                return null;
            var video = filler.Clip(StillPicture.FromRgba(rgba, CardPainter.Width, CardPainter.Height));
            _clips.Add((key, video));
            if (_clips.Count > Kept)
                _clips.RemoveAt(0);
            return video;
        }
    }

    /// <summary>The card as a PNG picture, or null when it can't be drawn on this machine.</summary>
    public byte[]? Png(Card card, bool withLogo)
    {
        withLogo &= card.Logo is not null;
        lock (_lock)
            return Draw(card, withLogo, painter => painter.Png(card, LogoFor(withLogo)));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _painter?.Dispose();
            _painter = null;
            _cannotDraw = true;
        }
    }

    private byte[]? Draw(Card card, bool withLogo, Func<CardPainter, byte[]> draw)
    {
        if (_cannotDraw)
            return null;
        try
        {
            return draw(_painter ??= new CardPainter());
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException or BadImageFormatException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // The drawing library has a part that is made for each kind of machine. Where it is missing, this never works.
            _cannotDraw = true;
            logger.LogWarning("The server can't draw on this machine, so between programmes stream links show the picture that says that nothing is on, not the programmes that come next. The reason: {Error}",
                (e.InnerException ?? e).Message);
            return null;
        }
        catch (Exception e)
        {
            var key = card.Id + (withLogo ? "+" : "-");
            if (_failed != key)
                logger.LogWarning("Could not draw the card that says what comes next: {Error}", e.Message);
            _failed = key;
            return null;
        }
    }

    private byte[] LogoFor(bool withLogo)
    {
        if (!withLogo || logo.Get() is not { } picture)
            return [];
        try
        {
            return File.ReadAllBytes(picture.Path);
        }
        catch (IOException)
        {
            return []; // The admin is replacing the logo at this moment.
        }
    }
}
