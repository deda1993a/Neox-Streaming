using System.Buffers;
using System.Globalization;
using System.Text;
using System.Xml;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Server.Tv;

namespace Neox.Server.Streaming;

/// <summary>
/// What outside players ask for through a stream link: an IPTV app on a TV, VLC, Kodi.
/// There is no login here. The long key in the address stands for the user, and the stream itself
/// only plays while that user is logged in on the site.
/// </summary>
public static class StreamApi
{
    private const string ChannelId = "neox";
    private const string NotLoggedIn = "This stream link is off, because its user is not logged in on the website. Log in there to switch it on.";
    private static readonly string[] GetOrHead = ["GET", "HEAD"];
    private static readonly byte[] EmptyPacket = MakeEmptyPacket();

    public static void MapStreamApi(this WebApplication app)
    {
        var api = app.MapGroup("/stream/{key}").WithMetadata(new AllowAnonymousAttribute());

        // The channel list that IPTV apps ask for. It names the stream, the logo and the programme guide.
        api.MapMethods("/channels.m3u", GetOrHead, async (string key, string? stream, HttpContext context, Accounts accounts, SettingsStore settings) =>
        {
            if (await FindUserAsync(key, accounts, settings) is null)
                return Results.NotFound();
            var channel = settings.Get<ChannelSettings>();
            var name = LiveChannel.OneLine(channel.Name).Replace('"', '\'').Replace(',', ' ');
            var address = BaseAddress(context, key);
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"#EXTM3U url-tvg=\"{address}/guide.xml\" x-tvg-url=\"{address}/guide.xml\"\n");
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:-1 tvg-id=\"{ChannelId}\" tvg-name=\"{name}\"");
            if (channel.LogoVersion is { } version)
                text.Append(CultureInfo.InvariantCulture, $" tvg-logo=\"{address}/logo?v={version}\"");
            text.Append(CultureInfo.InvariantCulture, $" group-title=\"{name}\",{name}\n{address}/{(stream == "ts" ? "tv.ts" : "tv.m3u8")}\n");
            NoStore(context);
            return Results.Text(text.ToString(), "audio/x-mpegurl", Encoding.UTF8);
        });

        api.MapMethods("/guide.xml", GetOrHead, async (string key, HttpContext context, Accounts accounts, SettingsStore settings, TvSchedule schedule, TimeProvider time, CancellationToken ct) =>
        {
            if (await FindUserAsync(key, accounts, settings) is null)
                return Results.NotFound();
            var now = time.GetUtcNow().UtcDateTime;
            var guide = await schedule.GuideAsync(now.AddHours(-6), now.AddDays(7), ct);
            NoStore(context);
            return Results.Bytes(Guide(guide, settings.Get<ChannelSettings>(), BaseAddress(context, key)), "application/xml");
        });

        api.MapMethods("/logo", GetOrHead, async (string key, Accounts accounts, SettingsStore settings, Logo logo) =>
            await FindUserAsync(key, accounts, settings) is not null && logo.Get() is { } picture
                ? Results.File(picture.Path, picture.ContentType)
                : Results.NotFound());

        api.MapMethods("/poster/{id:int}", GetOrHead, async (string key, int id, Accounts accounts, SettingsStore settings, IDbContextFactory<NeoxDb> factory, CancellationToken ct) =>
        {
            if (await FindUserAsync(key, accounts, settings) is null)
                return Results.NotFound();
            await using var db = await factory.CreateDbContextAsync(ct);
            var poster = await db.Media.Where(m => m.Id == id).Select(m => m.Poster).FirstOrDefaultAsync(ct);
            return poster is null ? Results.NotFound() : Results.File(poster, "image/jpeg");
        });

        // The channel as a live playlist. Its pieces are the video chunks, repackaged for players outside the browser.
        api.MapMethods("/tv.m3u8", GetOrHead, async (string key, HttpContext context, Accounts accounts, SettingsStore settings,
            Logins logins, ActivityGate gate, StreamUse use, LiveChannel channel, CancellationToken ct) =>
        {
            if (await FindUserAsync(key, accounts, settings) is not { } user)
                return Results.NotFound();
            if (!Playing(user, context, logins, gate, use))
                return Results.Text(NotLoggedIn, statusCode: StatusCodes.Status403Forbidden);
            NoStore(context);
            return await channel.PlaylistAsync(ct) is { } playlist
                ? Results.Text(playlist, "application/vnd.apple.mpegurl", Encoding.UTF8)
                : Results.Text("The channel has nothing to send right now.", statusCode: StatusCodes.Status404NotFound);
        });

        api.MapGet("/{mediaId:int}/{name}.ts", PieceAsync);
        api.MapMethods("/tv.ts", GetOrHead, PlainAsync);
    }

    /// <summary>Sends one piece of the playlist.</summary>
    private static async Task PieceAsync(
        string key, int mediaId, string name, HttpContext context, Accounts accounts, SettingsStore settings, Logins logins,
        ActivityGate gate, StreamUse use, LiveChannel channel, Library library, StreamPieces pieces, Filler filler, Cards cards, ILogger<StreamPieces> logger)
    {
        // The name is the number of the piece, then "-" and the milliseconds to send when it is cut short,
        // then "_" and the letters of the card when it is a round of the still clip that shows one.
        var cardAt = name.IndexOf('_');
        var card = cardAt < 0 ? null : name[(cardAt + 1)..];
        var parts = (cardAt < 0 ? name : name[..cardAt]).Split('-');
        int? keep = null;
        MediaEntry? media = null;
        LivePiece? piece = null;
        if (parts.Length > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || (parts.Length == 2 && !TryParse(parts[1], out keep))
            || await FindUserAsync(key, accounts, settings) is not { } user
            // Only pieces that are on the playlist right now are sent, so a link is no way into the video library.
            || (piece = channel.Find(mediaId, index, keep, card)) is null
            || (mediaId != Filler.MediaId && (media = await library.GetAsync(mediaId, context.RequestAborted)) is null))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!Playing(user, context, logins, gate, use))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync(NotLoggedIn);
            return;
        }

        // Logging out ends the piece that is being sent.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, logins.Watch(user.Id));
        context.Response.ContentType = "video/mp2t";
        context.Response.Headers.CacheControl = "private, max-age=60";
        try
        {
            if (media is null)
                await filler.WriteAsync(context.Response.BodyWriter, index, keep, null, 0, false, Picture(piece, user, cards), stop.Token);
            else
                await pieces.WriteAsync(context.Response.BodyWriter, media, index, keep, user, null, 0, false, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The player went away, or the user logged out.
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Could not send piece {Index} of {Title} to the stream link of {User}: {Error}", index, media?.Title ?? "the still clip", user.Name, e.Message);
            if (context.Response.HasStarted)
                context.Abort();
            else
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }

        static bool TryParse(string text, out int? value)
        {
            var ok = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            value = ok ? number : null;
            return ok;
        }
    }

    /// <summary>
    /// The channel as one endless transport stream, for players that take a plain address and nothing else.
    /// It sends the same pieces as the playlist, one after the other, each a few seconds before its time on air.
    /// </summary>
    private static async Task PlainAsync(
        string key, HttpContext context, Accounts accounts, SettingsStore settings, Logins logins, ActivityGate gate,
        StreamUse use, LiveChannel channel, Library library, StreamPieces pieces, Filler filler, Cards cards, ILogger<StreamPieces> logger)
    {
        if (await FindUserAsync(key, accounts, settings) is not { } user)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!Playing(user, context, logins, gate, use))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync(NotLoggedIn);
            return;
        }
        context.Response.ContentType = "video/mp2t";
        NoStore(context);
        if (HttpMethods.IsHead(context.Request.Method))
            return;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, logins.Watch(user.Id));
        var ct = stop.Token;
        var output = context.Response.BodyWriter;
        long? sent = null;
        long airing = -1;
        var programmes = 0;
        DateTime began = default;
        var quiet = 0;
        try
        {
            while (true)
            {
                // The link goes off when the admin switches links off, the user gets a new link, or their login ends.
                if (await FindUserAsync(key, accounts, settings) is not { } current || !Playing(current, context, logins, gate, use))
                    break;
                if (await channel.NextAsync(sent, ct) is not { } piece)
                {
                    // Nothing to send yet. An empty packet now and then keeps the connection and the player waiting.
                    await Task.Delay(500, ct);
                    if (++quiet % 4 == 0)
                    {
                        output.Write(EmptyPacket);
                        await output.FlushAsync(ct);
                    }
                    continue;
                }
                if (sent is null)
                    began = piece.Start;
                sent = piece.Sequence;
                MediaEntry? media = null;
                if (piece.MediaId != Filler.MediaId && (media = await library.GetAsync(piece.MediaId, ct)) is null)
                    continue;
                // In this one long stream only a change of programme is a jump: the rounds of the still clip run on,
                // until another card comes, which starts a new run of rounds.
                var changed = piece.AiringId != airing;
                if (changed)
                    programmes++;
                airing = piece.AiringId;
                // The times follow the clock of the channel, so they run on from one programme into the next.
                var startsAt = (piece.Start - began).TotalSeconds;
                try
                {
                    if (media is null)
                        await filler.WriteAsync(output, piece.Index, piece.KeepMs, startsAt, programmes, changed, Picture(piece, current, cards), ct);
                    else
                        await pieces.WriteAsync(output, media, piece.Index, piece.KeepMs, current, startsAt, programmes, changed, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Could not send piece {Index} of {Title} to the stream link of {User}: {Error}", piece.Index, media?.Title ?? "the still clip", current.Name, e.Message);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The player went away, or the user logged out. The stream ends here.
        }
    }

    /// <summary>
    /// What a round of the still clip shows to this user: the card that says what comes next, without the logo
    /// for a user who turned the logo off. Null for the built-in picture.
    /// </summary>
    private static TsVideo? Picture(LivePiece piece, User user, Cards cards) =>
        piece.Card is { } card ? cards.Video(card, user.ShowTvLogo) : null;

    private static async Task<User?> FindUserAsync(string key, Accounts accounts, SettingsStore settings) =>
        settings.Get<AccessSettings>().StreamLinks ? await accounts.GetByStreamKeyAsync(key) : null;

    /// <summary>False when the user of the link is not logged in. Otherwise notes that the link is playing.</summary>
    private static bool Playing(User user, HttpContext context, Logins logins, ActivityGate gate, StreamUse use)
    {
        if (!logins.TouchUser(user.Id))
            return false;
        gate.Touch(user.Id, ActivityGate.StreamTimeout);
        use.Note(user, context.Connection.RemoteIpAddress?.ToString());
        return true;
    }

    private static string BaseAddress(HttpContext context, string key) =>
        $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/stream/{key}";

    private static void NoStore(HttpContext context) => context.Response.Headers.CacheControl = "no-store";

    /// <summary>The programme guide in XMLTV, the format that IPTV apps read.</summary>
    private static byte[] Guide(List<GuideEntry> guide, ChannelSettings channel, string address)
    {
        using var buffer = new MemoryStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
        {
            xml.WriteStartElement("tv");
            xml.WriteAttributeString("generator-info-name", "Neox");
            xml.WriteStartElement("channel");
            xml.WriteAttributeString("id", ChannelId);
            xml.WriteElementString("display-name", channel.Name);
            if (channel.LogoVersion is { } version)
            {
                xml.WriteStartElement("icon");
                xml.WriteAttributeString("src", $"{address}/logo?v={version}");
                xml.WriteEndElement();
            }
            xml.WriteEndElement();

            foreach (var entry in guide)
            {
                var media = entry.Airing.Media;
                xml.WriteStartElement("programme");
                xml.WriteAttributeString("start", Stamp(entry.Airing.Start));
                xml.WriteAttributeString("stop", Stamp(entry.End));
                xml.WriteAttributeString("channel", ChannelId);
                xml.WriteElementString("title", media.Series?.Name ?? media.Title);
                if (media.Series is not null)
                    xml.WriteElementString("sub-title", media.Title);
                if (!string.IsNullOrWhiteSpace(media.Description))
                    xml.WriteElementString("desc", media.Description);
                if (media.Year is { } year)
                    xml.WriteElementString("date", year.ToString(CultureInfo.InvariantCulture));
                if (media.HasPoster)
                {
                    xml.WriteStartElement("icon");
                    xml.WriteAttributeString("src", $"{address}/poster/{media.Id}");
                    xml.WriteEndElement();
                }
                if (media.Series is not null)
                {
                    xml.WriteStartElement("episode-num");
                    xml.WriteAttributeString("system", "xmltv_ns");
                    xml.WriteString($"{Math.Max(media.Season - 1, 0)}.{Math.Max(media.Episode - 1, 0)}.");
                    xml.WriteEndElement();
                    xml.WriteStartElement("episode-num");
                    xml.WriteAttributeString("system", "onscreen");
                    xml.WriteString($"S{media.Season:D2}E{media.Episode:D2}");
                    xml.WriteEndElement();
                }
                xml.WriteStartElement("length");
                xml.WriteAttributeString("units", "seconds");
                xml.WriteString(Math.Round(media.DurationSeconds).ToString(CultureInfo.InvariantCulture));
                xml.WriteEndElement();
                if (entry.Airing.IsRepeat)
                    xml.WriteElementString("previously-shown", "");
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }
        return buffer.ToArray();

        static string Stamp(DateTime utc) => utc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
    }

    private static byte[] MakeEmptyPacket()
    {
        var packet = new byte[TsWriter.PacketSize];
        packet.AsSpan().Fill(0xFF);
        (packet[0], packet[1], packet[2], packet[3]) = (0x47, 0x1F, 0xFF, 0x10);
        return packet;
    }
}
