using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Neox.Chunker.Core;

public sealed record SourceStream(
    int Index, string Kind, string Codec, string? Language, string? Title, int Channels,
    int Width, int Height, double FrameRate, double PixelAspect, bool Default, bool Forced, bool IsPicture);

/// <param name="Format">The container, as ffprobe names it: "matroska,webm", "mpegts", "mpeg" and so on.</param>
public sealed record SourceInfo(double Duration, string Format, IReadOnlyList<SourceStream> Streams);

/// <summary>Runs ffmpeg and ffprobe.</summary>
public sealed class Ffmpeg
{
    private readonly string _ffmpeg;
    private readonly string _ffprobe;

    private Ffmpeg(string ffmpeg, string ffprobe) => (_ffmpeg, _ffprobe) = (ffmpeg, ffprobe);

    /// <summary>Looks in the given folder, then next to the app, then on the PATH. Returns null when ffmpeg is missing.</summary>
    public static Ffmpeg? Find(string? folder = null)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var folders = new[] { folder, AppContext.BaseDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Where(f => !string.IsNullOrWhiteSpace(f));
        foreach (var dir in folders)
        {
            var ffmpeg = Path.Combine(dir!, "ffmpeg" + suffix);
            var ffprobe = Path.Combine(dir!, "ffprobe" + suffix);
            if (File.Exists(ffmpeg) && File.Exists(ffprobe))
                return new Ffmpeg(ffmpeg, ffprobe);
        }
        return null;
    }

    public async Task<SourceInfo> ProbeAsync(string file, CancellationToken ct)
    {
        var json = await RunAsync(_ffprobe,
            ["-v", "error", "-show_streams", "-show_format", "-of", "json", file], null, ct);
        using var doc = JsonDocument.Parse(json);
        var duration = doc.RootElement.TryGetProperty("format", out var format) ? Number(format, "duration") : 0;
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().Select(s =>
        {
            var tags = s.TryGetProperty("tags", out var t) ? t : default;
            var disposition = s.GetProperty("disposition");
            return new SourceStream(
                s.GetProperty("index").GetInt32(),
                Text(s, "codec_type") ?? "",
                Text(s, "codec_name") ?? "unknown",
                Text(tags, "language") is { } l && l != "und" ? l : null,
                Text(tags, "title"),
                (int)Number(s, "channels"), (int)Number(s, "width"), (int)Number(s, "height"),
                Fraction(Text(s, "avg_frame_rate")),
                Fraction(Text(s, "sample_aspect_ratio")?.Replace(':', '/')) is > 0 and var aspect ? aspect : 1,
                Number(disposition, "default") == 1,
                Number(disposition, "forced") == 1,
                Number(disposition, "attached_pic") == 1);
        }).ToList();
        return new SourceInfo(duration, Text(format, "format_name") ?? "", streams);
    }

    /// <summary>
    /// Says whether the container gives every picture of a video stream the time at which it is shown.
    /// Matroska files with VC-1 and AVI files, for example, only give the time at which it is decoded.
    /// </summary>
    public async Task<bool> HasShowTimesAsync(string file, int stream, CancellationToken ct)
    {
        var packets = await RunAsync(_ffprobe, [
            "-v", "error", "-select_streams", stream.ToString(CultureInfo.InvariantCulture),
            "-show_entries", "packet=pts", "-read_intervals", "%+#120", "-of", "csv=p=0", file], null, ct);
        var times = packets.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return times.Length > 0 && times.All(t => long.TryParse(t.TrimEnd(','), out _));
    }

    /// <summary>
    /// Runs ffmpeg and reports how many seconds of the source are done.
    /// With <paramref name="output"/>, an output written to "pipe:1" is handed to it while ffmpeg runs.
    /// </summary>
    public async Task ConvertAsync(
        IEnumerable<string> arguments, Action<double>? progress, CancellationToken ct,
        Func<Stream, CancellationToken, Task>? output = null)
    {
        // Progress goes to the error stream, which keeps the normal output free for the video.
        using var process = Start(_ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-y", "-progress", "pipe:2", "-nostats", .. arguments]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var kill = stop.Token.Register(() => Kill(process));

        var errors = new Queue<string>();
        var messages = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
            {
                if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us))
                    progress?.Invoke(us / 1_000_000d);
                else if (!IsProgress(line) && line.Length > 0)
                {
                    errors.Enqueue(line);
                    if (errors.Count > 4)
                        errors.Dequeue();
                }
            }
        }, CancellationToken.None);

        Exception? failure = null;
        try
        {
            var stream = process.StandardOutput.BaseStream;
            if (output is null)
                await stream.CopyToAsync(Stream.Null, CancellationToken.None);
            else
                await output(stream, stop.Token);
        }
        catch (Exception e)
        {
            failure = e;
            await stop.CancelAsync(); // Nobody reads the video any more, so ffmpeg has to stop.
        }
        await messages;
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (failure is not null && errors.Count == 0)
            throw failure;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg failed: {string.Join('\n', errors)}");
        if (failure is not null)
            throw failure;
    }

    private static readonly string[] ProgressKeys =
        ["frame=", "fps=", "stream_", "bitrate=", "total_size=", "out_time", "dup_frames=", "drop_frames=", "speed=", "progress="];

    private static bool IsProgress(string line) => ProgressKeys.Any(key => line.StartsWith(key, StringComparison.Ordinal));

    private static Process Start(string exe, IEnumerable<string> arguments)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // ffmpeg writes UTF-8. Windows would read it in the code page of the console,
                // which garbles track titles such as "Rendezői kommentár".
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.Start();
        return process;
    }

    private static void Kill(Process process)
    {
        try { process.Kill(true); }
        catch (InvalidOperationException) { }
    }

    private static async Task<string> RunAsync(string exe, IEnumerable<string> arguments, Action<string>? onLine, CancellationToken ct)
    {
        using var process = Start(exe, arguments);
        await using var kill = ct.Register(() => Kill(process));
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var output = new StringBuilder();
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (onLine is null)
                output.AppendLine(line);
            else
                onLine(line);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var lines = (await errors).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)} failed: {string.Join('\n', lines.TakeLast(4))}");
        }
        return output.ToString();
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ToString() : null;

    private static double Number(JsonElement e, string name) =>
        double.TryParse(Text(e, name), CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double Fraction(string? text)
    {
        var parts = (text ?? "").Split('/');
        return parts.Length == 2
            && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var a)
            && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var b) && b > 0 ? a / b : 0;
    }
}
