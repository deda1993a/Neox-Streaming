using System.Globalization;
using System.Text;
using Neox.Shared;

namespace Neox.Server.Services;

/// <summary>Writes HLS playlists that cover the whole title, so players show its full length.</summary>
public static class Playlists
{
    public static string Master(MediaManifest manifest, IReadOnlyList<AudioTrack> audio)
    {
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n");
        var preferred = audio.FirstOrDefault(a => a.Default) ?? audio.FirstOrDefault();
        foreach (var track in audio)
        {
            // The id makes the name unique, which HLS demands. The player shows its own labels.
            text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"{track.Id} {Quote(track.Label)}\",");
            if (track.Language is { } language)
                text.Append(CultureInfo.InvariantCulture, $"LANGUAGE=\"{Quote(language)}\",");
            text.Append(CultureInfo.InvariantCulture,
                $"DEFAULT={(track == preferred ? "YES" : "NO")},AUTOSELECT=YES,CHANNELS=\"{track.Channels}\",URI=\"{track.Id}.m3u8\"\n");
        }

        var codecs = preferred is null ? manifest.Video.Codec : $"{manifest.Video.Codec},{preferred.Codec}";
        var bandwidth = PeakBandwidth(manifest.Video) + (audio.Count > 0 ? audio.Max(PeakBandwidth) : 0);
        text.Append(CultureInfo.InvariantCulture,
            $"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},CODECS=\"{codecs}\",RESOLUTION={manifest.Video.Width}x{manifest.Video.Height}");
        if (manifest.Video.FrameRate > 0)
            text.Append(CultureInfo.InvariantCulture, $",FRAME-RATE={manifest.Video.FrameRate:F3}");
        if (preferred is not null)
            text.Append(",AUDIO=\"audio\"");
        return text.Append(CultureInfo.InvariantCulture, $"\n{manifest.Video.Id}.m3u8\n").ToString();
    }

    public static string Track(ChunkedTrack track)
    {
        var longest = (int)Math.Ceiling(track.Segments.Max(s => s.Duration));
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-TARGETDURATION:{longest}\n#EXT-X-MAP:URI=\"files/{track.InitFile}\"\n");
        foreach (var segment in track.Segments)
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{segment.Duration:F6},\nfiles/{segment.File}\n");
        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }

    private static long PeakBandwidth(ChunkedTrack track) =>
        (long)track.Segments.Max(s => s.Size * 8 / Math.Max(s.Duration, 0.5));

    private static string Quote(string text) => new(text.Where(c => c != '"' && !char.IsControl(c)).ToArray());
}
