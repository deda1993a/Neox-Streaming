using Neox.Server.Services;
using Neox.Shared;

namespace Neox.Tests;

public class PlaylistsTests
{
    private static readonly VideoTrack Video = new()
    {
        Id = "v", Codec = "avc1.64001F", CodecName = "h264", InitFile = "v/init.mp4", Width = 1280, Height = 720, FrameRate = 25,
        Segments = [new Segment("v/00000.m4s", 6.4, 800_000), new Segment("v/00001.m4s", 6, 600_000), new Segment("v/00002.m4s", 2.52, 100_000)],
    };

    private static AudioTrack Sound(string id, string codec, string? language, bool isDefault = false, string? copyOf = null) => new()
    {
        Id = id, Codec = codec, CodecName = codec.StartsWith("mp4a") ? "aac" : "ac3", InitFile = $"{id}/init.mp4", Label = id, Language = language,
        Channels = 2, Default = isDefault, CompatibleCopyOf = copyOf, Segments = [new Segment($"{id}/00000.m4s", 14.92, 120_000)],
    };

    [Fact]
    public void A_track_playlist_covers_the_whole_title_so_the_player_shows_its_full_length()
    {
        var text = Playlists.Track(Video);

        var lengths = text.Split('\n').Where(l => l.StartsWith("#EXTINF:")).Select(l => double.Parse(l[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(14.92, lengths.Sum(), 6);
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:VOD", text);
        Assert.Contains("#EXT-X-TARGETDURATION:7", text);
        Assert.Contains("#EXT-X-MAP:URI=\"files/v/init.mp4\"", text);
        Assert.Contains("files/v/00002.m4s", text);
        Assert.EndsWith("#EXT-X-ENDLIST\n", text);
    }

    [Fact]
    public void The_main_playlist_offers_every_sound_track_and_marks_the_default()
    {
        var manifest = new MediaManifest { Id = "x", Title = "Film", Duration = 14.92, Video = Video };
        var audio = new[] { Sound("a0", "mp4a.40.2", "hun"), Sound("a1", "ac-3", "eng", isDefault: true) };

        var text = Playlists.Master(manifest, audio);

        Assert.Contains("LANGUAGE=\"hun\",DEFAULT=NO", text);
        Assert.Contains("LANGUAGE=\"eng\",DEFAULT=YES", text);
        Assert.Contains("URI=\"a1.m3u8\"", text);
        Assert.Contains("CODECS=\"avc1.64001F,ac-3\"", text);
        Assert.Contains("RESOLUTION=1280x720", text);
        Assert.EndsWith("\nv.m3u8\n", text);
    }
}
