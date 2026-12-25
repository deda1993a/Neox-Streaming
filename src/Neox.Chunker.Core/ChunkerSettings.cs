using System.Text.Json;
using System.Text.Json.Serialization;
using Neox.Shared;

namespace Neox.Chunker.Core;

/// <summary>Settings of the chunker apps, kept in the user's profile. Also holds the OneDrive sign-in.</summary>
public sealed class ChunkerSettings : ITokenStore
{
    public string ClientId { get; set; } = "";
    public string Tenant { get; set; } = "common";
    public string RemoteFolder { get; set; } = "Neox";
    public string OutputFolder { get; set; } = "";
    public string FfmpegFolder { get; set; } = "";
    public int ChunkSeconds { get; set; } = 6;
    public bool AddCompatibleAudio { get; set; } = true;
    public bool Upload { get; set; } = true;
    public bool DeleteAfterUpload { get; set; } = true;

    /// <summary>Where Microsoft's sign-in and Graph are. Only differs for national clouds and in tests.</summary>
    public string Authority { get; set; } = new OneDriveOptions().Authority;
    public string GraphUrl { get; set; } = new OneDriveOptions().GraphUrl;

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "NeoxChunker");
    private static string SettingsFile => Path.Combine(Dir, "settings.json");
    private static string TokenFile => Path.Combine(Dir, "onedrive.token");

    public static ChunkerSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
                return JsonSerializer.Deserialize<ChunkerSettings>(File.ReadAllText(SettingsFile)) ?? new();
        }
        catch (JsonException) { }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    [JsonIgnore]
    public OneDriveOptions OneDrive => new() { ClientId = ClientId, Tenant = Tenant, Authority = Authority, GraphUrl = GraphUrl };

    public (OneDriveAuth Auth, OneDriveClient Client) Connect()
    {
        var http = new HttpClient(OneDriveClient.CreateHandler()) { Timeout = TimeSpan.FromMinutes(30) };
        var auth = new OneDriveAuth(http, () => OneDrive, this, OneDriveAuth.WriteScope);
        return (auth, new OneDriveClient(http, () => OneDrive, auth));
    }

    async Task<string?> ITokenStore.LoadAsync(CancellationToken ct) =>
        File.Exists(TokenFile) ? await File.ReadAllTextAsync(TokenFile, ct) : null;

    async Task ITokenStore.SaveAsync(string? refreshToken, CancellationToken ct)
    {
        if (refreshToken is null)
        {
            File.Delete(TokenFile);
            return;
        }
        Directory.CreateDirectory(Dir);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) // On Windows the profile folder is already private to the user.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var writer = new StreamWriter(TokenFile, options);
        await writer.WriteAsync(refreshToken.AsMemory(), ct);
    }
}
