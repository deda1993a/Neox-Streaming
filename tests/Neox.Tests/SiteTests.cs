using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Server.Tv;
using Neox.Shared;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>Who gets in where. The whole server runs, on a real database.</summary>
public class SiteAccessTests(Site site) : IClassFixture<Site>
{
    private static readonly string[] Pages =
    [
        "/", "/tv", "/guide", "/settings", "/watch/1", "/series/1",
        "/admin", "/admin/users", "/admin/storage", "/admin/library", "/admin/schedule", "/admin/downloads", "/admin/channel", "/admin/title?id=1",
    ];

    [DatabaseFact]
    public async Task Without_a_login_every_page_leads_to_the_login_page()
    {
        var browser = site.NewBrowser();
        foreach (var page in Pages)
        {
            using var response = await browser.Http.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location!.AbsolutePath == "/login",
                $"{page} answered {(int)response.StatusCode} {response.Headers.Location}");
        }
    }

    [DatabaseFact]
    public async Task Without_a_login_the_player_gets_no_video_no_guide_and_no_picture()
    {
        var browser = site.NewBrowser();
        string[] addresses =
        [
            "/api/tv", "/api/tv/logo", "/api/media/1", "/api/media/1/poster", "/api/media/1/master.m3u8", "/api/media/1/v.m3u8",
            "/api/media/1/files/v/init.mp4", "/api/media/1/files/v/00000.m4s",
        ];
        foreach (var address in addresses)
        {
            using var response = await browser.Http.GetAsync(address);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{address} answered {(int)response.StatusCode}");
        }
        using var presence = await browser.Http.PostAsync("/api/presence", null);
        Assert.Equal(HttpStatusCode.Unauthorized, presence.StatusCode);
        using var preferences = await browser.Http.PostAsJsonAsync("/api/preferences", new { quickJumps = true });
        Assert.Equal(HttpStatusCode.Unauthorized, preferences.StatusCode);
    }

    [DatabaseFact]
    public async Task Only_the_login_page_and_its_looks_are_open_to_everyone()
    {
        var browser = site.NewBrowser();
        using var login = await browser.Http.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        // The first user got its password from a setting here, so the page has no word about a password in the log.
        Assert.DoesNotContain("Created the first user", await login.Content.ReadAsStringAsync());
        using var style = await browser.Http.GetAsync("/css/site.css");
        Assert.Equal(HttpStatusCode.OK, style.StatusCode);
        using var nothing = await browser.Http.GetAsync("/no-such-page");
        Assert.NotEqual(HttpStatusCode.OK, nothing.StatusCode);
    }

    [DatabaseFact]
    public async Task A_wrong_password_is_refused_and_the_right_one_logs_in()
    {
        var browser = site.NewBrowser();
        using (var wrong = await browser.LogInAsync("admin", "not-the-password"))
        {
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
            Assert.Contains("The name or the password is wrong.", await wrong.Content.ReadAsStringAsync());
        }
        using (var still = await browser.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.Redirect, still.StatusCode);

        // The first admin has the password from the configuration. Names don't mind capitals.
        using (var right = await browser.LogInAsync("Admin", Site.AdminPassword))
        {
            Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
            Assert.Equal("/", right.Headers.Location!.OriginalString);
        }
        foreach (var page in Pages.Where(p => !p.Contains("/1") && !p.Contains("id=1")))
        {
            using var response = await browser.Http.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page} answered {(int)response.StatusCode}");
        }
        using var tv = await browser.Http.GetAsync("/api/tv");
        Assert.Equal(HttpStatusCode.OK, tv.StatusCode);
    }

    [DatabaseFact]
    public async Task A_user_who_is_not_an_admin_is_kept_out_of_the_admin_pages()
    {
        await site.Database.ChangeAsync(db => db.Users.Add(Seed.User("viewer", "viewer-pass-1")));
        var browser = site.NewBrowser();
        (await browser.LogInAsync("viewer", "viewer-pass-1")).Dispose();

        using (var home = await browser.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.DoesNotContain("href=\"/admin\"", await browser.Http.GetStringAsync("/"));
        foreach (var page in Pages.Where(p => p.StartsWith("/admin")))
        {
            using var response = await browser.Http.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location!.AbsolutePath == "/",
                $"{page} answered {(int)response.StatusCode} {response.Headers.Location}");
        }
        // Sending an admin form by hand is turned away too. The hidden field is taken from a page the user may open.
        using var post = await browser.PostAsync("/settings", "/admin/users?handler=Access", ("hours", "1"), ("streamLinks", "false"));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal("/", post.Headers.Location!.AbsolutePath);
        Assert.True(site.Service<SettingsStore>().Get<AccessSettings>().StreamLinks);
    }

    [DatabaseFact]
    public async Task Logging_out_ends_the_login_on_every_browser()
    {
        var user = Seed.User("twice", "twice-pass-1");
        await site.Database.ChangeAsync(db => db.Users.Add(user));
        var first = site.NewBrowser();
        var second = site.NewBrowser();
        (await first.LogInAsync("twice", "twice-pass-1")).Dispose();
        (await second.LogInAsync("twice", "twice-pass-1")).Dispose();
        Assert.True(site.Service<Logins>().IsLoggedIn(user.Id));
        Assert.Equal(2, await site.Database.ReadAsync(db => db.Logins.CountAsync(l => l.UserId == user.Id)));

        using (var logout = await first.LogOutAsync())
        {
            Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
            Assert.Equal("/login", logout.Headers.Location!.OriginalString);
        }
        Assert.False(site.Service<Logins>().IsLoggedIn(user.Id));
        Assert.Equal(0, await site.Database.ReadAsync(db => db.Logins.CountAsync(l => l.UserId == user.Id)));
        foreach (var browser in new[] { first, second })
        {
            using var page = await browser.Http.GetAsync("/");
            Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
            using var video = await browser.Http.GetAsync("/api/tv");
            Assert.Equal(HttpStatusCode.Unauthorized, video.StatusCode);
        }
    }

    [DatabaseFact]
    public async Task A_new_password_ends_the_logins_of_the_other_browsers()
    {
        await site.Database.ChangeAsync(db => db.Users.Add(Seed.User("changer", "old-password-1")));
        var here = site.NewBrowser();
        var elsewhere = site.NewBrowser();
        (await here.LogInAsync("changer", "old-password-1")).Dispose();
        (await elsewhere.LogInAsync("changer", "old-password-1")).Dispose();

        using (var tooShort = await here.PostAsync("/settings", "/settings?handler=Password", ("current", "old-password-1"), ("password", "short")))
            Assert.Contains("at least 8 characters", await tooShort.Content.ReadAsStringAsync());
        using (var wrong = await here.PostAsync("/settings", "/settings?handler=Password", ("current", "guess"), ("password", "new-password-1")))
            Assert.Contains("The current password is wrong.", await wrong.Content.ReadAsStringAsync());
        using (var changed = await here.PostAsync("/settings", "/settings?handler=Password", ("current", "old-password-1"), ("password", "new-password-1")))
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);

        using (var same = await here.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.OK, same.StatusCode); // The browser that changed it stays logged in.
        using (var other = await elsewhere.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.Redirect, other.StatusCode);
        using (var old = await elsewhere.LogInAsync("changer", "old-password-1"))
            Assert.Equal(HttpStatusCode.OK, old.StatusCode); // The login page again, with the error.
    }
}

/// <summary>Trying passwords one after the other. On a server of its own, so that it doesn't lock the other tests out.</summary>
public class LoginLimitSiteTests(Site site) : IClassFixture<Site>
{
    [DatabaseFact]
    public async Task Guessing_passwords_is_stopped_after_ten_tries_a_minute()
    {
        var browser = site.NewBrowser();
        for (var i = 1; i <= 10; i++)
        {
            using var guess = await browser.LogInAsync("admin", $"guess-number-{i}");
            Assert.Equal(HttpStatusCode.OK, guess.StatusCode);
        }
        using var next = await browser.LogInAsync("admin", Site.AdminPassword);
        Assert.Equal(HttpStatusCode.TooManyRequests, next.StatusCode);
        using var page = await browser.Http.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
    }
}

/// <summary>
/// The rules of the storage, from the admin connecting OneDrive to a viewer playing a title:
/// nothing is fetched while nobody is logged in, and every fetch is in the log.
/// </summary>
public class OneDrivePlaybackSiteTests(Site site) : IClassFixture<Site>
{
    private const string Folder = "clip-title-1a2b3c4d";

    [DatabaseFact]
    public async Task From_connecting_OneDrive_to_playing_a_title_and_logging_out()
    {
        var microsoft = site.Microsoft;
        var manifest = Seed.Manifest("Clip title", chunks: 12);
        foreach (var (name, bytes) in Seed.Files(manifest))
            microsoft.Files[$"Neox/{Folder}/{name}"] = bytes;
        // A title whose upload is still running: its manifest, which goes up last, is not there yet.
        microsoft.Files["Neox/half-uploaded-5e6f7a8b/v/init.mp4"] = Clip.VideoInit;

        // The admin enters the client id and connects OneDrive with the code that the page shows.
        var admin = site.NewBrowser();
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();
        (await admin.PostAsync("/admin/storage", "/admin/storage",
            ("kind", "OneDrive"), ("clientId", FakeMicrosoft.ClientId), ("tenant", "common"), ("oneDriveFolder", "/Neox/"), ("localFolder", ""))).Dispose();
        Assert.Contains("OneDrive is not connected.", await admin.Http.GetStringAsync("/admin/storage"));
        (await admin.PostAsync("/admin/storage", "/admin/storage?handler=Connect")).Dispose();
        var waiting = await admin.Http.GetStringAsync("/admin/storage");
        Assert.Contains("ABCD2345", waiting);
        Assert.Contains("https://microsoft.com/devicelogin", waiting);
        Assert.Equal("Files.Read offline_access", microsoft.LastScope); // The server asks for no more than reading.
        microsoft.Approve();
        await Site.UntilAsync(async () => (await admin.Http.GetStringAsync("/admin/storage")).Contains("OneDrive is connected."), "the storage page says that OneDrive is connected");
        // The sign-in is kept encrypted: the token itself is nowhere in the settings table.
        var stored = await site.Database.ReadAsync(db => db.Settings.SingleAsync(s => s.Name == "OneDriveToken"));
        Assert.DoesNotContain("refresh-", stored.Value);

        // With everything set up but nobody logged in, the server asks OneDrive for nothing.
        (await admin.LogOutAsync()).Dispose();
        var library = site.Service<Library>();
        var asked = microsoft.DriveRequests;
        library.StartScan();
        await Site.UntilAsync(() => Task.FromResult(!library.Scan.Running), "the scan gives up");
        Assert.Equal("The scan stopped, because nobody is logged in any more.", library.Scan.Message);
        Assert.Equal(asked, microsoft.DriveRequests);

        // Logged in again, the scan finds the finished title and leaves the unfinished one alone.
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();
        (await admin.PostAsync("/admin/library", "/admin/library?handler=Scan")).Dispose();
        await Site.UntilAsync(() => Task.FromResult(!library.Scan.Running), "the scan ends");
        Assert.Equal("1 title added.", library.Scan.Message);
        Assert.Equal(["half-uploaded-5e6f7a8b: no manifest yet. The upload may still be running."], library.Scan.Problems);
        var id = await site.Database.ReadAsync(db => db.Media.Select(m => m.Id).SingleAsync());

        // The player is told the full running time, and the playlist covers the whole title.
        var info = await admin.Http.GetFromJsonAsync<JsonElement>($"/api/media/{id}");
        Assert.Equal(12 * Seed.ChunkSeconds, info.GetProperty("duration").GetDouble(), 6);
        var playlist = await admin.Http.GetStringAsync($"/api/media/{id}/v.m3u8");
        Assert.Equal(12, Regex.Matches(playlist, "#EXTINF:6.400000,").Count);
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:VOD", playlist);
        Assert.EndsWith("#EXT-X-ENDLIST\n", playlist);

        // Playing: the chunks arrive unchanged, byte for byte, and the server fetches the next four ahead.
        Assert.Equal(Clip.VideoInit, await admin.Http.GetByteArrayAsync($"/api/media/{id}/files/v/init.mp4"));
        Assert.Equal(Clip.Video, await admin.Http.GetByteArrayAsync($"/api/media/{id}/files/v/00000.m4s"));
        await Site.UntilAsync(async () => (await LogAsync()).Count == 6, "the first chunk and the four after it are in the download log");
        var log = await LogAsync();
        Assert.Equal(["v/00000.m4s", "v/00001.m4s", "v/00002.m4s", "v/00003.m4s", "v/00004.m4s", "v/init.mp4"], log.Select(l => l.File).Order(StringComparer.Ordinal));
        Assert.All(log, entry =>
        {
            Assert.Equal("admin", entry.UserName);
            Assert.Equal(id, entry.MediaId);
            Assert.Equal("Clip title", entry.Title);
            Assert.Null(entry.Error);
            Assert.False(entry.ViaStreamLink);
            Assert.Equal(entry.File == "v/init.mp4" ? Clip.VideoInit.Length : Clip.Video.Length, entry.Bytes);
            Assert.Equal(entry.File is "v/init.mp4" or "v/00000.m4s" ? DownloadReason.Playing : DownloadReason.Ahead, entry.Reason);
        });

        // A chunk that is on the server already is not fetched again, and the fetching ahead moves on with the viewer.
        Assert.Equal(Clip.Video, await admin.Http.GetByteArrayAsync($"/api/media/{id}/files/v/00002.m4s"));
        await Site.UntilAsync(async () => (await LogAsync()).Count == 8, "chunks five and six are fetched ahead of chunk two");
        Assert.Equal(1, microsoft.Sent.Count(path => path.EndsWith("/v/00002.m4s")));

        // Only names from the manifest are served.
        using (var other = await admin.Http.GetAsync($"/api/media/{id}/files/{MediaManifest.FileName}"))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);

        // Every file that left OneDrive is in the log exactly once. The manifest was read for the scan, not for a viewer.
        var sent = microsoft.Sent.Where(path => !path.EndsWith(MediaManifest.FileName)).Select(path => path[$"Neox/{Folder}/".Length..]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(sent, (await LogAsync()).Select(l => l.File).Order(StringComparer.Ordinal));
        Assert.Equal(8, sent.Count);

        // Logging out closes the door: no video for that browser, and no request to OneDrive from then on.
        (await admin.LogOutAsync()).Dispose();
        Assert.Equal(0, site.Service<ActivityGate>().OnlineCount);
        asked = microsoft.DriveRequests;
        using (var after = await admin.Http.GetAsync($"/api/media/{id}/files/v/00009.m4s"))
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        var refused = new ChunkRequest(1, "admin", id, "Clip title", Folder, "v/00010.m4s", false, DownloadReason.Playing);
        await Assert.ThrowsAsync<NobodyOnlineException>(() => site.Service<ChunkStore>().OpenAsync(refused, default));
        await Task.Delay(300);
        Assert.Equal(asked, microsoft.DriveRequests);
        // Even the refused try is written down.
        await Site.UntilAsync(async () => await site.Database.ReadAsync(db => db.Downloads.AnyAsync(d => d.File == "v/00010.m4s" && d.Error != null)), "the refused download is in the log");

        Task<List<DownloadLog>> LogAsync() => site.Database.ReadAsync(db => db.Downloads.Where(d => d.Error == null).ToListAsync());
    }
}

/// <summary>What the player is told about the subtitles of a title, and which of their files it gets.</summary>
public class SubtitleSiteTests(Site site) : IClassFixture<Site>
{
    private const string Folder = "disc-title-0a1b2c3d";

    [DatabaseFact]
    public async Task The_player_gets_text_subtitles_and_the_picture_subtitles_of_discs()
    {
        var microsoft = site.Microsoft;
        var manifest = Seed.Manifest("Disc title") with
        {
            Subtitles =
            [
                new SubtitleTrack { Id = "s0", Label = "Hungarian", Language = "hun", CodecName = "subrip", OriginalFile = "s0.original.srt", WebVttFile = "s0.vtt" },
                new SubtitleTrack { Id = "s1", Label = "English", Language = "eng", CodecName = "hdmv_pgs_subtitle", OriginalFile = "s1.original.sup" },
                new SubtitleTrack { Id = "s2", Label = "German", Language = "ger", CodecName = "dvd_subtitle", OriginalFile = "s2.original.mks", Forced = true },
                new SubtitleTrack { Id = "s3", Label = "From a TV recording", CodecName = "dvb_subtitle", OriginalFile = "s3.original.mks" },
            ],
        };
        var files = Seed.Files(manifest);
        files["s0.original.srt"] = "1\n00:00:01,000 --> 00:00:02,000\nSzia\n"u8.ToArray();
        files["s0.vtt"] = "WEBVTT\n\n00:01.000 --> 00:02.000\nSzia\n"u8.ToArray();
        files["s1.original.sup"] = PgsFile.Make(1920, 1080, (1, 2, 660, 900, 600, 120));
        files["s2.original.mks"] = [0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4];
        files["s3.original.mks"] = [0x1A, 0x45, 0xDF, 0xA3, 9, 9];
        foreach (var (name, bytes) in files)
            microsoft.Files[$"Neox/{Folder}/{name}"] = bytes;
        var media = Seed.Media(manifest, Folder);
        await site.Database.ChangeAsync(db => db.Media.Add(media));
        await site.Service<SettingsStore>().SaveAsync(new StorageSettings { Kind = StorageKind.OneDrive, ClientId = FakeMicrosoft.ClientId, OneDriveFolder = "Neox" });
        await site.Service<ITokenStore>().SaveAsync(microsoft.IssueRefreshToken(), default);

        var browser = site.NewBrowser();
        (await browser.LogInAsync("admin", Site.AdminPassword)).Dispose();

        // The player is told about the tracks it can show: text, and the pictures of Blu-rays and DVDs.
        var info = await browser.Http.GetFromJsonAsync<JsonElement>($"/api/media/{media.Id}");
        var listed = info.GetProperty("subtitles").EnumerateArray()
            .Select(s => $"{s.GetProperty("label").GetString()} {s.GetProperty("kind").GetString()} {s.GetProperty("url").GetString()}").ToList();
        Assert.Equal(
        [
            $"Hungarian text /api/media/{media.Id}/files/s0.vtt",
            $"English pgs /api/media/{media.Id}/files/s1.original.sup",
            $"German vobsub /api/media/{media.Id}/files/s2.original.mks",
        ], listed);
        Assert.True(info.GetProperty("subtitles")[2].GetProperty("forced").GetBoolean());

        // Their files arrive unchanged.
        using (var text = await browser.Http.GetAsync($"/api/media/{media.Id}/files/s0.vtt"))
        {
            Assert.Equal("text/vtt", text.Content.Headers.ContentType?.MediaType);
            Assert.Equal(files["s0.vtt"], await text.Content.ReadAsByteArrayAsync());
        }
        foreach (var name in new[] { "s1.original.sup", "s2.original.mks" })
        {
            using var pictures = await browser.Http.GetAsync($"/api/media/{media.Id}/files/{name}");
            Assert.Equal(HttpStatusCode.OK, pictures.StatusCode);
            Assert.Equal("application/octet-stream", pictures.Content.Headers.ContentType?.MediaType);
            Assert.Equal(files[name], await pictures.Content.ReadAsByteArrayAsync());
        }

        // A file that the player has no use for is not handed out, and not fetched from OneDrive either.
        foreach (var name in new[] { "s0.original.srt", "s3.original.mks" })
        {
            using var unused = await browser.Http.GetAsync($"/api/media/{media.Id}/files/{name}");
            Assert.Equal(HttpStatusCode.NotFound, unused.StatusCode);
        }
        Assert.DoesNotContain(microsoft.Sent, path => path.EndsWith("s0.original.srt") || path.EndsWith("s3.original.mks"));

        // Subtitle files are downloads like any other: each one is in the log.
        await Site.UntilAsync(async () => (await site.Database.ReadAsync(db => db.Downloads.CountAsync(d => d.Error == null))) == 3, "the three subtitle files are in the download log");
        var log = await site.Database.ReadAsync(db => db.Downloads.Select(d => d.File).ToListAsync());
        Assert.Equal(["s0.vtt", "s1.original.sup", "s2.original.mks"], log.Order(StringComparer.Ordinal));
    }
}

/// <summary>The stream link for outside players, from the first request to the logout.</summary>
public class StreamLinkSiteTests(Site site) : IClassFixture<Site>
{
    private const string Folder = "one-chunk-9c8d7e6f";
    private const string Off = "This stream link is off, because its user is not logged in on the website. Log in there to switch it on.";

    [DatabaseFact]
    public async Task The_link_plays_the_programme_that_is_on_while_its_user_is_logged_in_and_stops_at_logout()
    {
        var microsoft = site.Microsoft;
        var manifest = Seed.Manifest("One chunk");
        foreach (var (name, bytes) in Seed.Files(manifest))
            microsoft.Files[$"Neox/{Folder}/{name}"] = bytes;
        var media = Seed.Media(manifest, Folder);
        var viewer = Seed.User("viewer", "viewer-pass-1");
        await site.Database.ChangeAsync(db =>
        {
            db.Media.Add(media);
            db.Users.Add(viewer);
        });
        await site.Service<SettingsStore>().SaveAsync(new StorageSettings { Kind = StorageKind.OneDrive, ClientId = FakeMicrosoft.ClientId, OneDriveFolder = "Neox" });
        await site.Service<ITokenStore>().SaveAsync(microsoft.IssueRefreshToken(), default);
        var key = (await site.Service<Accounts>().ChangeStreamKeyAsync(viewer.Id))!.StreamKey!;

        // The title goes on air in a few seconds, as a slot of the programme.
        var zone = site.Service<SettingsStore>().Get<ChannelSettings>().Zone;
        var start = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow.AddSeconds(4), zone);
        await site.Database.ChangeAsync(db => db.Slots.Add(new Slot { Kind = SlotKind.Single, MediaId = media.Id, Date = DateOnly.FromDateTime(start), Time = TimeOnly.FromDateTime(start) }));
        await site.Service<TvSchedule>().RebuildAsync();

        // Nobody is logged in: the link names the channel and its guide, but plays nothing and fetches nothing.
        var player = site.NewPlayer();
        foreach (var address in new[] { "tv.m3u8", "tv.ts", $"{media.Id}/0.ts", "0/0.ts" })
        {
            using var refused = await player.GetAsync($"/stream/{key}/{address}");
            Assert.True(refused.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{address} answered {(int)refused.StatusCode}");
        }
        using (var off = await player.GetAsync($"/stream/{key}/tv.m3u8"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
            Assert.Equal(Off, await off.Content.ReadAsStringAsync());
        }
        var channels = await player.GetStringAsync($"/stream/{key}/channels.m3u");
        Assert.StartsWith("#EXTM3U", channels);
        Assert.Contains($"/stream/{key}/guide.xml", channels);
        Assert.EndsWith($"/stream/{key}/tv.m3u8\n", channels);
        Assert.EndsWith($"/stream/{key}/tv.ts\n", await player.GetStringAsync($"/stream/{key}/channels.m3u?stream=ts"));
        var guide = await player.GetStringAsync($"/stream/{key}/guide.xml");
        Assert.Contains("<title>One chunk</title>", guide);
        Assert.Contains("<length units=\"seconds\">6</length>", guide);
        foreach (var address in new[] { "channels.m3u", "guide.xml", "tv.m3u8", "tv.ts" })
        {
            using var unknown = await player.GetAsync($"/stream/{key[..^1]}x/{address}");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        Assert.Equal(0, microsoft.DriveRequests);

        // The user logs in on the site. The player asks for the playlist and finds the programme in it.
        var browser = site.NewBrowser();
        (await browser.LogInAsync("viewer", "viewer-pass-1")).Dispose();
        var playlist = await player.GetStringAsync($"/stream/{key}/tv.m3u8");
        Assert.StartsWith("#EXTM3U", playlist);
        Assert.DoesNotContain("#EXT-X-ENDLIST", playlist); // It is live: the list goes on.
        var piece = Regex.Match(playlist, $@"^{media.Id}/0(-\d+)?\.ts$", RegexOptions.Multiline);
        Assert.True(piece.Success, $"The programme is not on the playlist:\n{playlist}");

        // The piece is the chunk from OneDrive, repackaged: all 160 pictures and the sound, in a sound structure.
        using (var response = await player.GetAsync($"/stream/{key}/{piece.Value}"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("video/mp2t", response.Content.Headers.ContentType!.MediaType);
            var stream = TransportStream.Read(await response.Content.ReadAsByteArrayAsync());
            Assert.Empty(stream.Faults);
            Assert.Equal(160, stream.Of(0x100).Count());
            Assert.NotEmpty(stream.Of(0x20A));
        }
        string[] files = ["a0/00000.m4s", "a0/init.mp4", "v/00000.m4s", "v/init.mp4"];
        Assert.Equal(files.Select(f => $"Neox/{Folder}/{f}"), microsoft.Sent.Order(StringComparer.Ordinal));
        await Site.UntilAsync(async () => (await LogAsync()).Count == 4, "the four files are in the download log");
        Assert.All(await LogAsync(), entry =>
        {
            Assert.Equal("viewer", entry.UserName);
            Assert.True(entry.ViaStreamLink);
            Assert.Null(entry.Error);
            Assert.Contains(entry.File, files);
        });

        // The plain stream runs until the user logs out on the site. Then it ends at once.
        using (var plain = await player.GetAsync($"/stream/{key}/tv.ts", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            await using var body = await plain.Content.ReadAsStreamAsync();
            var buffer = new byte[188 * 50];
            await body.ReadExactlyAsync(buffer);
            for (var i = 0; i < buffer.Length; i += 188)
                Assert.Equal(0x47, buffer[i]);

            (await browser.LogOutAsync()).Dispose();
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var left = new byte[65536];
            while (await body.ReadAsync(left, patience.Token) > 0)
            {
            }
        }

        // Logged out: nothing plays, and nothing more is fetched.
        var asked = microsoft.DriveRequests;
        foreach (var address in new[] { "tv.m3u8", "tv.ts", piece.Value })
        {
            using var refused = await player.GetAsync($"/stream/{key}/{address}");
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{address} answered {(int)refused.StatusCode}");
        }
        await Task.Delay(300);
        Assert.Equal(asked, microsoft.DriveRequests);

        // Logged in again it plays again. The admin's switch and a new link both turn the old address off.
        (await browser.LogInAsync("viewer", "viewer-pass-1")).Dispose();
        using (var again = await player.GetAsync($"/stream/{key}/tv.m3u8"))
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        await site.Service<SettingsStore>().SaveAsync(new AccessSettings { StreamLinks = false });
        foreach (var address in new[] { "channels.m3u", "guide.xml", "tv.m3u8", "tv.ts" })
        {
            using var off = await player.GetAsync($"/stream/{key}/{address}");
            Assert.True(off.StatusCode == HttpStatusCode.NotFound, $"{address} answered {(int)off.StatusCode}");
        }
        await site.Service<SettingsStore>().SaveAsync(new AccessSettings());
        (await browser.PostAsync("/settings", "/settings?handler=StreamLink")).Dispose();
        var renewed = (await site.Database.ReadAsync(db => db.Users.SingleAsync(u => u.Id == viewer.Id))).StreamKey!;
        Assert.NotEqual(key, renewed);
        Assert.Contains($"/stream/{renewed}", await browser.Http.GetStringAsync("/settings"));
        using (var old = await player.GetAsync($"/stream/{key}/tv.m3u8"))
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        using (var fresh = await player.GetAsync($"/stream/{renewed}/tv.m3u8"))
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);

        Task<List<DownloadLog>> LogAsync() => site.Database.ReadAsync(db => db.Downloads.ToListAsync());
    }
}

/// <summary>Between two programmes the channel says what comes next: on a card for stream links, as a list for the browser.</summary>
public class ComingUpSiteTests(Site site) : IClassFixture<Site>
{
    // A picture of one colour, twice as wide as high.
    private static readonly byte[] Logo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAADklEQVR42mP4z8DwH4QBEfcD/f6tu5kAAAAASUVORK5CYII=");

    [DatabaseFact]
    public async Task While_a_programme_is_coming_stream_links_show_the_card_with_it_and_the_browser_lists_it()
    {
        var series = new Series { Name = "A Show" };
        var media = Seed.Media(Seed.Manifest("The pilot", series: "A Show", episode: 3), "a-show-s01e03-1a2b3c4d", series);
        var viewer = Seed.User("viewer", "viewer-pass-1");
        var plain = Seed.User("plain", "plain-pass-1");
        plain.ShowTvLogo = false;
        await site.Database.ChangeAsync(db =>
        {
            db.Media.Add(media);
            db.Users.AddRange(viewer, plain);
        });
        var accounts = site.Service<Accounts>();
        var key = (await accounts.ChangeStreamKeyAsync(viewer.Id))!.StreamKey!;
        var plainKey = (await accounts.ChangeStreamKeyAsync(plain.Id))!.StreamKey!;
        Assert.True(await site.Service<Logo>().SaveAsync(Logo));

        // The episode goes on air in an hour.
        var zone = site.Service<SettingsStore>().Get<ChannelSettings>().Zone;
        var start = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow.AddHours(1), zone);
        await site.Database.ChangeAsync(db => db.Slots.Add(new Slot { Kind = SlotKind.Single, MediaId = media.Id, Date = DateOnly.FromDateTime(start), Time = TimeOnly.FromDateTime(start) }));
        await site.Service<TvSchedule>().RebuildAsync();

        var browser = site.NewBrowser();
        (await browser.LogInAsync("viewer", "viewer-pass-1")).Dispose();
        (await site.NewBrowser().LogInAsync("plain", "plain-pass-1")).Dispose();
        var player = site.NewPlayer();

        // Nothing is on. The playlist lists rounds of the still clip, each with the letters of the card it shows.
        var playlist = await player.GetStringAsync($"/stream/{key}/tv.m3u8");
        var piece = Regex.Match(playlist, @"^0/\d+_([0-9a-f]{12})\.ts$", RegexOptions.Multiline);
        Assert.True(piece.Success, $"The playlist names no card:\n{playlist}");
        Assert.Contains(",Coming up next\n", playlist);

        // A round is 160 pictures of the card with silence, in a sound structure. It is made by the server: nothing is downloaded.
        byte[] withLogo;
        using (var response = await player.GetAsync($"/stream/{key}/{piece.Value}"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("video/mp2t", response.Content.Headers.ContentType!.MediaType);
            withLogo = await response.Content.ReadAsByteArrayAsync();
            var stream = TransportStream.Read(withLogo);
            Assert.Empty(stream.Faults);
            Assert.Equal(160, stream.Of(0x100).Count());
            Assert.NotEmpty(stream.Of(0x20A));
            Assert.Equal([(0x100, 0x1B, (string?)null), (0x20A, 0x0F, null)], stream.Maps.Single().Tracks);
        }
        Assert.Equal(0, site.Microsoft.DriveRequests);

        // The viewer who turned the channel logo off gets the same round without the logo, which takes fewer bytes.
        var withoutLogo = await player.GetByteArrayAsync($"/stream/{plainKey}/{piece.Value}");
        Assert.Empty(TransportStream.Read(withoutLogo).Faults);
        Assert.InRange(withoutLogo.Length, 50_000, withLogo.Length - 1_000);

        // A round is only sent under the letters of its card.
        var number = piece.Value[2..piece.Value.IndexOf('_')];
        foreach (var address in new[] { $"0/{number}.ts", $"0/{number}_0123456789ab.ts", $"0/{number}_.ts" })
        {
            using var refused = await player.GetAsync($"/stream/{key}/{address}");
            Assert.True(refused.StatusCode == HttpStatusCode.NotFound, $"{address} answered {(int)refused.StatusCode}");
        }

        // The plain stream starts with the card too.
        using (var plainStream = await player.GetAsync($"/stream/{key}/tv.ts", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, plainStream.StatusCode);
            await using var body = await plainStream.Content.ReadAsStreamAsync();
            var buffer = new byte[188 * 400];
            await body.ReadExactlyAsync(buffer);
            var stream = TransportStream.Read(buffer);
            Assert.Equal([(0x100, 0x1B, (string?)null), (0x20A, 0x0F, null)], stream.Maps[0].Tracks);
            Assert.NotEmpty(stream.Of(0x100));
        }

        // The player in the browser is told the same: nothing is on, and what comes next.
        var tv = await browser.Http.GetFromJsonAsync<JsonElement>("/api/tv");
        Assert.Equal(JsonValueKind.Null, tv.GetProperty("current").ValueKind);
        Assert.Equal("A Show S01E03 · The pilot", tv.GetProperty("next").GetProperty("title").GetString());
        var coming = Assert.Single(tv.GetProperty("upcoming").EnumerateArray());
        Assert.Equal(("A Show", "S01E03 · The pilot"), (coming.GetProperty("title").GetString(), coming.GetProperty("detail").GetString()));
        Assert.InRange((coming.GetProperty("start").GetDateTime().ToUniversalTime() - DateTime.UtcNow).TotalMinutes, 58, 60);

        // The admin sees the card on the channel page.
        var admin = site.NewBrowser();
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();
        var page = await admin.Http.GetStringAsync("/admin/channel");
        Assert.Contains("Between two programmes", page);
        Assert.Contains("This is the card as it is right now.", page);
        var picture = Convert.FromBase64String(Regex.Match(page, "src=\"data:image/png;base64,([A-Za-z0-9+/=]+)\"").Groups[1].Value);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], picture[..4]);
    }
}

/// <summary>While nothing is planned, the channel has no card to show.</summary>
public class NothingPlannedSiteTests(Site site) : IClassFixture<Site>
{
    [DatabaseFact]
    public async Task With_nothing_planned_stream_links_show_the_built_in_picture_and_the_admin_sees_an_example_of_the_card()
    {
        var viewer = Seed.User("viewer", "viewer-pass-1");
        await site.Database.ChangeAsync(db => db.Users.Add(viewer));
        var key = (await site.Service<Accounts>().ChangeStreamKeyAsync(viewer.Id))!.StreamKey!;
        var browser = site.NewBrowser();
        (await browser.LogInAsync("viewer", "viewer-pass-1")).Dispose();
        var player = site.NewPlayer();

        var playlist = await player.GetStringAsync($"/stream/{key}/tv.m3u8");
        var piece = Regex.Match(playlist, @"^0/\d+\.ts$", RegexOptions.Multiline);
        Assert.True(piece.Success, $"The playlist has no round of the still clip:\n{playlist}");
        Assert.DoesNotContain("_", playlist.Replace("#EXT-X-", ""));
        var stream = TransportStream.Read(await player.GetByteArrayAsync($"/stream/{key}/{piece.Value}"));
        Assert.Empty(stream.Faults);
        Assert.Equal(160, stream.Of(0x100).Count());

        var tv = await browser.Http.GetFromJsonAsync<JsonElement>("/api/tv");
        Assert.Equal(JsonValueKind.Null, tv.GetProperty("current").ValueKind);
        Assert.Equal(JsonValueKind.Null, tv.GetProperty("next").ValueKind);
        Assert.Equal(0, tv.GetProperty("upcoming").GetArrayLength());

        var admin = site.NewBrowser();
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();
        var page = await admin.Http.GetStringAsync("/admin/channel");
        Assert.Contains("the programmes on this card are made up", page);
        Assert.Contains("src=\"data:image/png;base64,", page);
    }
}

/// <summary>The storage page with an app that is registered for "My organization only", which is what Microsoft's form offers first.</summary>
public class OneOrganizationSiteTests(Site site) : IClassFixture<Site>
{
    private const string Directory = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";

    [DatabaseFact]
    public async Task An_app_for_one_organization_connects_once_its_directory_ID_is_entered()
    {
        site.Microsoft.OnlyDirectory = Directory;
        var admin = site.NewBrowser();
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();

        Task SaveAsync(string tenant, string directory) => admin.PostAsync("/admin/storage", "/admin/storage",
            ("kind", "OneDrive"), ("clientId", FakeMicrosoft.ClientId), ("tenant", tenant), ("directory", directory), ("oneDriveFolder", "Neox"), ("localFolder", ""));
        async Task<string> ConnectAsync()
        {
            (await admin.PostAsync("/admin/storage", "/admin/storage?handler=Connect")).Dispose();
            return WebUtility.HtmlDecode(await admin.Http.GetStringAsync("/admin/storage"));
        }

        // With the account type for any organization, Microsoft refuses. The page says what to change.
        await SaveAsync("organizations", "");
        var refused = await ConnectAsync();
        Assert.Contains("The app registration is for one organization only. Choose the account type \"My organization only\" and enter the Directory (tenant) ID", refused);
        Assert.Contains("AADSTS50059", refused);
        Assert.Contains("OneDrive is not connected.", refused);

        // That account type needs the ID. Without one nothing is saved.
        await SaveAsync("directory", " ");
        var missing = WebUtility.HtmlDecode(await admin.Http.GetStringAsync("/admin/storage"));
        Assert.Contains("Enter the Directory (tenant) ID of your app registration.", missing);
        Assert.Equal("organizations", site.Service<SettingsStore>().Get<StorageSettings>().Tenant);

        await SaveAsync("directory", $" {Directory.ToUpperInvariant()} ");
        Assert.Equal(Directory, site.Service<SettingsStore>().Get<StorageSettings>().Tenant);
        var saved = await admin.Http.GetStringAsync("/admin/storage");
        Assert.Matches("<option value=\"directory\" selected(=\"selected\")?>", saved);
        Assert.Contains($"name=\"directory\" value=\"{Directory}\"", saved);

        Assert.Contains("ABCD2345", await ConnectAsync());
        site.Microsoft.Approve();
        await Site.UntilAsync(async () => (await admin.Http.GetStringAsync("/admin/storage")).Contains("OneDrive is connected."), "the storage page says that OneDrive is connected");
        Assert.Equal(1, site.Microsoft.Count("POST", $"/{Directory}/oauth2/v2.0/devicecode"));

        // One of the three other account types takes the ID out of the settings again.
        await SaveAsync("common", Directory);
        Assert.Equal("common", site.Service<SettingsStore>().Get<StorageSettings>().Tenant);
    }
}

/// <summary>A server that gets no password for its first user, so it makes one up and writes it into its log.</summary>
public sealed class FirstStartSite : Site
{
    public LogLines Written { get; } = new();

    protected override string? FirstPassword => null;
    protected override ILoggerProvider Log => Written;
}

public class FirstStartSiteTests(FirstStartSite site) : IClassFixture<FirstStartSite>
{
    private const string Hint = "Created the first user";

    [DatabaseFact]
    public async Task The_login_page_says_where_the_first_password_is_until_somebody_logs_in()
    {
        var browser = site.NewBrowser();
        Assert.Contains(Hint, await browser.Http.GetStringAsync("/login"));

        var line = Assert.Single(site.Written.Lines, written => written.StartsWith(Hint));
        var password = Regex.Match(line, "Log in as \"admin\" with the password (\\S+) and change it").Groups[1].Value;
        Assert.Equal(14, password.Length);
        using var wrong = await browser.LogInAsync("admin", password + "x");
        Assert.Contains(Hint, await wrong.Content.ReadAsStringAsync());

        using var login = await browser.LogInAsync("admin", password);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.DoesNotContain(Hint, await site.NewBrowser().Http.GetStringAsync("/login"));
    }
}

/// <summary>A server whose clock the test moves, to see what a day without activity does.</summary>
public sealed class ClockedSite : Site
{
    public FakeTime Time { get; } = new(DateTimeOffset.UtcNow);

    protected override TimeProvider Clock => Time;
}

public class LoginExpirySiteTests(ClockedSite site) : IClassFixture<ClockedSite>
{
    [DatabaseFact]
    public async Task A_login_ends_after_a_day_without_activity_and_not_before()
    {
        var user = Seed.User("sleeper", "sleeper-pass-1");
        await site.Database.ChangeAsync(db => db.Users.Add(user));
        var browser = site.NewBrowser();
        (await browser.LogInAsync("sleeper", "sleeper-pass-1")).Dispose();

        // Two visits, each 23 hours after the one before: the login lasts, because it is never a day without activity.
        for (var visit = 0; visit < 2; visit++)
        {
            site.Time.Advance(TimeSpan.FromHours(23));
            using var page = await browser.Http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        site.Time.Advance(TimeSpan.FromHours(24.1));
        Assert.False(site.Service<Logins>().IsLoggedIn(user.Id));
        using (var late = await browser.Http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.Redirect, late.StatusCode);
            Assert.Equal("/login", late.Headers.Location!.AbsolutePath);
        }
        Assert.Equal(0, await site.Database.ReadAsync(db => db.Logins.CountAsync(l => l.UserId == user.Id)));
    }

    [DatabaseFact]
    public async Task Watching_through_the_stream_link_keeps_the_login_and_a_silent_link_lets_it_end()
    {
        var user = Seed.User("watcher", "watcher-pass-1");
        await site.Database.ChangeAsync(db => db.Users.Add(user));
        var key = (await site.Service<Accounts>().ChangeStreamKeyAsync(user.Id))!.StreamKey!;
        var browser = site.NewBrowser();
        var player = site.NewPlayer();
        (await browser.LogInAsync("watcher", "watcher-pass-1")).Dispose();

        // Three days of watching on the TV, with the browser closed.
        for (var evening = 0; evening < 3; evening++)
        {
            site.Time.Advance(TimeSpan.FromHours(20));
            using var playlist = await player.GetAsync($"/stream/{key}/tv.m3u8");
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        }
        using (var page = await browser.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        // Then a day of nothing at all.
        site.Time.Advance(TimeSpan.FromHours(24.1));
        using (var playlist = await player.GetAsync($"/stream/{key}/tv.m3u8"))
            Assert.Equal(HttpStatusCode.Forbidden, playlist.StatusCode);
        using (var page = await browser.Http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
    }

    [DatabaseFact]
    public async Task The_admin_sets_how_long_a_login_lasts()
    {
        var user = Seed.User("brief", "brief-pass-1");
        await site.Database.ChangeAsync(db => db.Users.Add(user));
        var admin = site.NewBrowser();
        (await admin.LogInAsync("admin", Site.AdminPassword)).Dispose();
        try
        {
            (await admin.PostAsync("/admin/users", "/admin/users?handler=Access", ("hours", "2"), ("streamLinks", "true"))).Dispose();
            Assert.Equal(2, site.Service<SettingsStore>().Get<AccessSettings>().LoginHours);

            var browser = site.NewBrowser();
            (await browser.LogInAsync("brief", "brief-pass-1")).Dispose();
            site.Time.Advance(TimeSpan.FromHours(1.9));
            using (var page = await browser.Http.GetAsync("/"))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            site.Time.Advance(TimeSpan.FromHours(2.1));
            using (var page = await browser.Http.GetAsync("/"))
                Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        }
        finally
        {
            await site.Service<SettingsStore>().SaveAsync(new AccessSettings());
        }
    }
}
