using System.Diagnostics;
using System.Text;
using Neox.Chunker.Core;

namespace Neox.Tests.Support;

/// <summary>Marks a test that runs ffmpeg. It is skipped where ffmpeg and ffprobe are not installed.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (Ffmpeg.Find() is null)
            Skip = "Needs ffmpeg and ffprobe on the PATH.";
    }
}

/// <summary>Asks ffmpeg and ffprobe what is in a file, so tests can compare a source with what was made of it.</summary>
public static class Tools
{
    public static async Task<string> RunAsync(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // ffmpeg writes UTF-8. Windows would read it in the code page of the console.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} failed:\n{await errors}");
        return await output;
    }

    public static Task FfmpegAsync(params string[] arguments) =>
        RunAsync("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", .. arguments]);

    /// <summary>A checksum of every compressed packet of a track, in order. Equal lists mean that nothing was compressed again.</summary>
    public static async Task<List<string>> PacketsAsync(string file, string track) =>
        Lines(await RunAsync("ffprobe", "-v", "error", "-select_streams", track, "-show_entries", "packet=data_hash", "-show_data_hash", "md5", "-of", "csv=p=0", file));

    /// <summary>A checksum of every picture of the video after decoding, in the order they are shown.</summary>
    public static async Task<List<string>> PicturesAsync(string file) =>
        Lines(await RunAsync("ffmpeg", "-hide_banner", "-nostdin", "-loglevel", "error", "-i", file, "-map", "0:v:0", "-f", "framemd5", "-"))
            .Where(line => !line.StartsWith('#')).Select(line => line.Split(',')[^1].Trim()).ToList();

    /// <summary>One line for each track: its kind and coding, such as "video h264".</summary>
    public static async Task<List<string>> TracksAsync(string file) =>
        // For a transport stream ffprobe names every track twice, once under its programme. The number tells them apart.
        Lines(await RunAsync("ffprobe", "-v", "error", "-show_entries", "stream=index,codec_name,codec_type", "-of", "csv=p=0", file))
            .Select(line => line.Split(',')).DistinctBy(parts => parts[0]).Select(parts => $"{parts[2]} {parts[1]}").ToList();

    /// <summary>The time of a track's first picture or sound, in seconds. Without a track: the earliest time in the file.</summary>
    public static async Task<double> StartAsync(string file, string? track = null)
    {
        string[] what = track is null ? ["-show_entries", "format=start_time"] : ["-select_streams", track, "-show_entries", "stream=start_time"];
        var text = Lines(await RunAsync("ffprobe", ["-v", "error", .. what, "-of", "csv=p=0", file]))[0];
        return double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>For each packet of a track whether it is a key frame.</summary>
    public static async Task<List<bool>> KeyFramesAsync(string file, string track) =>
        Lines(await RunAsync("ffprobe", "-v", "error", "-select_streams", track, "-show_entries", "packet=flags", "-of", "csv=p=0", file))
            .Select(line => line.StartsWith('K')).ToList();

    public static async Task<double> SecondsAsync(string file) =>
        double.Parse((await RunAsync("ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file)).Trim(), System.Globalization.CultureInfo.InvariantCulture);

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.TrimEnd(',')).ToList();
}
