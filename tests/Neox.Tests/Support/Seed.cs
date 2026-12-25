using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Shared;

namespace Neox.Tests.Support;

/// <summary>Makes users and titles for tests. The titles are built from the still clip, so their chunks are real.</summary>
public static class Seed
{
    public const double ChunkSeconds = 6.4;

    /// <summary>The manifest of a title whose every chunk is the still clip.</summary>
    public static MediaManifest Manifest(string title, int chunks = 1, string? series = null, int? episode = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Title = title,
        Series = series,
        Season = series is null ? null : 1,
        Episode = episode,
        Duration = chunks * ChunkSeconds,
        TimeOffset = 1,
        Video = new VideoTrack
        {
            Id = "v",
            Codec = "avc1.64001f",
            CodecName = "h264",
            Width = 1280,
            Height = 720,
            FrameRate = 25,
            InitFile = "v/init.mp4",
            Segments = Segments("v", chunks, Clip.Video.Length),
            FirstTime = 1,
        },
        Audio =
        [
            new AudioTrack
            {
                Id = "a0",
                Codec = "mp4a.40.2",
                CodecName = "aac",
                Label = "English stereo",
                Language = "eng",
                Channels = 2,
                Default = true,
                InitFile = "a0/init.mp4",
                Segments = Segments("a0", chunks, Clip.Sound.Length),
                FirstTime = 1,
            },
        ],
    };

    /// <summary>The files of such a title by name, as the chunker would have written them.</summary>
    public static Dictionary<string, byte[]> Files(MediaManifest manifest)
    {
        var files = new Dictionary<string, byte[]>
        {
            [MediaManifest.FileName] = System.Text.Encoding.UTF8.GetBytes(manifest.ToJson()),
            [manifest.Video.InitFile] = Clip.VideoInit,
            [manifest.Audio[0].InitFile] = Clip.SoundInit,
        };
        foreach (var segment in manifest.Video.Segments)
            files[segment.File] = Clip.Video;
        foreach (var segment in manifest.Audio[0].Segments)
            files[segment.File] = Clip.Sound;
        return files;
    }

    public static User User(string name, string password, bool admin = false)
    {
        var user = new User { Name = name, IsAdmin = admin };
        Accounts.SetPassword(user, password);
        return user;
    }

    /// <summary>A title as the library keeps it after a scan.</summary>
    public static Media Media(MediaManifest manifest, string folder, Series? series = null) => new()
    {
        Key = manifest.Id,
        Folder = folder,
        Title = manifest.Title,
        Series = series,
        Season = manifest.Season ?? 0,
        Episode = manifest.Episode ?? 0,
        DurationSeconds = manifest.Duration,
        ManifestJson = manifest.ToJson(),
    };

    private static List<Segment> Segments(string track, int count, int size) =>
        Enumerable.Range(0, count).Select(i => new Segment($"{track}/{i:D5}.m4s", ChunkSeconds, size)).ToList();
}
