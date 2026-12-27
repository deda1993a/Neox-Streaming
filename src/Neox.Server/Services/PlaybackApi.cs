using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Neox.Server.Data;
using Neox.Server.Storage;
using Neox.Server.Streaming;
using Neox.Server.Tv;

namespace Neox.Server.Services;

/// <summary>Everything that the player in the browser asks for.</summary>
public static class PlaybackApi
{
    private const string PlaylistType = "application/vnd.apple.mpegurl";

    public sealed record Preferences(bool? QuickJumps, bool? ShowTvLogo);

    public static void MapPlaybackApi(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // Pages call this while they are open. The gate has already noted the user when it gets here.
        api.MapPost("/presence", () => Results.NoContent());

        api.MapPost("/preferences", async (Preferences change, ClaimsPrincipal user, Accounts accounts) =>
        {
            await accounts.UpdateAsync(user.UserId(), u =>
            {
                u.QuickJumps = change.QuickJumps ?? u.QuickJumps;
                u.ShowTvLogo = change.ShowTvLogo ?? u.ShowTvLogo;
            });
            return Results.NoContent();
        });

        api.MapGet("/tv", async (TvSchedule schedule, TimeProvider time, CancellationToken ct) =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            // What is on, if anything, and the programmes after it: as many as the card between two programmes names.
            var entries = await schedule.FromAsync(now, Card.MaxEntries + 1, ct);
            var coming = entries.Where(e => e.Airing.Start > now).Take(Card.MaxEntries).ToList();
            return Results.Ok(new
            {
                ServerTime = now,
                Current = Programme(entries.FirstOrDefault(e => e.Airing.Start <= now)),
                Next = Programme(coming.FirstOrDefault()),
                Upcoming = coming.Select(Coming),
            });
        });

        api.MapGet("/tv/logo", (Logo logo, HttpContext context) =>
        {
            if (logo.Get() is not { } picture)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, max-age=31536000";
            return Results.File(picture.Path, picture.ContentType);
        });

        api.MapGet("/media/{id:int}/poster", async (int id, IDbContextFactory<NeoxDb> factory, HttpContext context, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var poster = await db.Media.Where(m => m.Id == id).Select(m => m.Poster).FirstOrDefaultAsync(ct);
            if (poster is null)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.File(poster, "image/jpeg");
        });

        api.MapGet("/media/{id:int}", async (int id, Library library, CancellationToken ct) =>
        {
            if (await library.GetAsync(id, ct) is not { } media)
                return Results.NotFound();
            var manifest = media.Manifest;
            return Results.Ok(new
            {
                media.Id,
                media.Title,
                manifest.Duration,
                manifest.TimeOffset,
                Video = new
                {
                    manifest.Video.Codec, manifest.Video.CodecName, manifest.Video.Width, manifest.Video.Height,
                    manifest.Video.PixelAspect, manifest.Video.DecodeTimes, manifest.Video.FirstTime,
                },
                Audio = manifest.Audio.Select(a => new { a.Id, a.Label, a.Language, a.Codec, a.CodecName, a.Default, a.CompatibleCopyOf }),
                // Text subtitles, and the picture subtitles of DVDs and Blu-rays, which the player draws itself.
                Subtitles = manifest.Subtitles.Where(s => s.PlayerFile is not null)
                    .Select(s => new { s.Id, s.Label, s.Language, s.Default, s.Forced, Kind = s.PlayerKind, Url = $"/api/media/{id}/files/{s.PlayerFile}" }),
            });
        });

        // The player names the audio tracks that the browser can play.
        api.MapGet("/media/{id:int}/master.m3u8", async (int id, string? audio, Library library, CancellationToken ct) =>
        {
            if (await library.GetAsync(id, ct) is not { } media)
                return Results.NotFound();
            var wanted = audio?.Split(',');
            var tracks = media.Manifest.Audio.Where(a => wanted is null || wanted.Contains(a.Id)).ToList();
            return Results.Text(Playlists.Master(media.Manifest, tracks), PlaylistType);
        });

        api.MapGet("/media/{id:int}/{track}.m3u8", async (int id, string track, Library library, CancellationToken ct) =>
            (await library.GetAsync(id, ct))?.Track(track) is { } found
                ? Results.Text(Playlists.Track(found), PlaylistType)
                : Results.NotFound());

        api.MapGet("/media/{id:int}/files/{**file}", SendFileAsync);
    }

    private static async Task<IResult> SendFileAsync(
        int id, string file, ClaimsPrincipal principal, HttpContext context,
        Library library, Accounts accounts, ChunkStore store, ReadAhead ahead, ILogger<ChunkStore> logger, CancellationToken ct)
    {
        // Only names from the manifest are served, so a request can't reach any other file.
        if (await library.GetAsync(id, ct) is not { } media || !media.Files.Contains(file))
            return Results.NotFound();
        var user = await accounts.GetAsync(principal.UserId());
        var request = new ChunkRequest(principal.UserId(), principal.Identity!.Name!, id, media.Title, media.Folder, file,
            user?.QuickJumps ?? false, DownloadReason.Playing);
        try
        {
            if (media.Chunks.TryGetValue(file, out var chunk))
                ahead.Watch(request, chunk.Track.Segments, chunk.Index);
            var stream = await store.OpenAsync(request, ct);
            context.Response.Headers[HeaderNames.CacheControl] = "private, max-age=600";
            var type = file.EndsWith(".vtt") ? "text/vtt"
                : file.StartsWith("v/") ? "video/mp4"
                : media.Chunks.ContainsKey(file) || file.EndsWith(".mp4") ? "audio/mp4"
                : "application/octet-stream";
            return Results.Stream(stream, type, enableRangeProcessing: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Results.Empty; // The viewer jumped somewhere else.
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not send {File} of {Title}: {Error}", file, media.Title, e.Message);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>A programme as the list of what comes next names it, in the same two lines as the card of stream links.</summary>
    private static object Coming(GuideEntry entry)
    {
        var (title, detail) = Card.Lines(entry);
        return new { Title = title, Detail = detail, entry.Airing.Start };
    }

    private static object? Programme(GuideEntry? entry) => entry is null ? null : new
    {
        entry.Airing.Id,
        entry.Airing.MediaId,
        Title = entry.Airing.Media.FullTitle,
        entry.Airing.Start,
        entry.End,
        Duration = entry.Airing.DurationSeconds,
        entry.Airing.IsRepeat,
    };
}
