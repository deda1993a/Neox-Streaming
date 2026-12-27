using Neox.Chunker.Core;
using Neox.Shared;

const string Usage = """
    Cuts videos into chunks without compressing them again.

    neox-chunk <video files> [options]
      --out <folder>          Where the chunks go (default: the current folder)
      --seconds <n>           Shortest chunk length in seconds (default: 6)
      --no-aac                Don't add an AAC copy of sound that isn't AAC (AC3, DTS, FLAC)
      --upload                Upload to OneDrive when done
      --remote <folder>       OneDrive folder (default: Neox)
      --client-id <id>        Client id of your Microsoft app registration (remembered)
      --tenant <who>          The accounts that the app registration is for (remembered): common for any
                              (the default), consumers for personal ones, organizations for work or school
                              ones, or the Directory (tenant) ID of an app for "My organization only"
      --title, --series, --season, --episode, --year, --description
                              Override what is read from the file name
    """;

var settings = ChunkerSettings.Load();
var files = new List<string>();
var values = new Dictionary<string, string>();
var upload = false;
var compatible = true;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--help" or "-h": Console.WriteLine(Usage); return 0;
        case "--upload": upload = true; break;
        case "--no-aac": compatible = false; break;
        case "--out" or "--seconds" or "--remote" or "--client-id" or "--tenant" or "--title" or "--series" or "--season" or "--episode" or "--year" or "--description" when i + 1 < args.Length:
            values[args[i][2..]] = args[++i];
            break;
        case var a when a.StartsWith('-'): return Fail($"Unknown or incomplete option {a}\n\n{Usage}");
        default: files.Add(args[i]); break;
    }
}
if (files.Count == 0)
    return Fail(Usage);
if (Ffmpeg.Find(settings.FfmpegFolder) is not { } ffmpeg)
    return Fail("ffmpeg and ffprobe were not found. Install ffmpeg, or put both files next to this program.");

foreach (var name in (string[])["seconds", "season", "episode", "year"])
{
    if (values.TryGetValue(name, out var text) && (!int.TryParse(text, out var number) || number < (name == "seconds" ? 1 : 0)))
        return Fail($"--{name} needs a number.");
}
if (values.TryGetValue("tenant", out var who) && OneDriveOptions.ReadTenant(who) is null)
    return Fail("--tenant needs common, consumers, organizations or the Directory (tenant) ID of your app registration.");
int? Int(string name) => values.TryGetValue(name, out var text) ? int.Parse(text) : null;

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

try
{
    Uploader? uploader = null;
    if (upload)
    {
        if (values.TryGetValue("client-id", out var clientId))
            settings.ClientId = clientId;
        if (values.TryGetValue("tenant", out var tenant))
            settings.Tenant = OneDriveOptions.ReadTenant(tenant)!;
        if (clientId is not null || tenant is not null)
            settings.Save();
        var (auth, drive) = settings.Connect();
        if (!await auth.IsSignedInAsync(cancel.Token))
        {
            var code = await auth.StartSignInAsync(cancel.Token);
            Console.WriteLine($"Open {code.VerificationUri} and enter the code {code.UserCode}");
            await auth.CompleteSignInAsync(code, cancel.Token);
        }
        uploader = new Uploader(drive);
    }

    var chunker = new VideoChunker(ffmpeg);
    foreach (var file in files)
    {
        var parsed = FileNameParser.Parse(file);
        var info = parsed with
        {
            Title = values.GetValueOrDefault("title", parsed.Title),
            Series = values.GetValueOrDefault("series", parsed.Series!),
            Season = Int("season") ?? parsed.Season,
            Episode = Int("episode") ?? parsed.Episode,
            Year = Int("year") ?? parsed.Year,
            Description = values.GetValueOrDefault("description"),
        };
        Console.WriteLine(file);
        var result = await chunker.ChunkAsync(file, values.GetValueOrDefault("out", "."), info,
            new ChunkOptions { ChunkSeconds = Int("seconds") ?? 6, AddCompatibleAudio = compatible },
            new Percent("  Cutting"), cancel.Token);
        Console.WriteLine($"\r  Cut into {result.Manifest.Video.Segments.Count} chunks: {result.Folder}");
        foreach (var warning in result.Warnings)
            Console.WriteLine($"  Note: {warning}");
        if (uploader is not null)
        {
            await uploader.UploadAsync(result.Folder, values.GetValueOrDefault("remote", settings.RemoteFolder), new Percent("  Uploading"), cancel.Token);
            Console.WriteLine("\r  Uploaded to OneDrive ");
        }
    }
    return 0;
}
catch (OperationCanceledException)
{
    return Fail("\nStopped.");
}
catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or Neox.Shared.OneDriveSignInRequiredException)
{
    return Fail($"\n{e.Message}");
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

sealed class Percent(string label) : IProgress<double>
{
    private int _last = -1;

    public void Report(double value)
    {
        var percent = (int)(value * 100);
        if (Console.IsOutputRedirected || Interlocked.Exchange(ref _last, percent) == percent)
            return;
        Console.Write($"\r{label} {percent}% ");
    }
}
