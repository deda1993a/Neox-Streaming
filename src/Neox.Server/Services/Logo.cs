using Neox.Server.Data;

namespace Neox.Server.Services;

/// <summary>The channel logo that lies over the TV picture.</summary>
public sealed class Logo(SettingsStore settings, string dataFolder)
{
    public const int MaxBytes = 2_000_000;
    private string File => Path.Combine(dataFolder, "logo");

    public (string Path, string ContentType)? Get()
    {
        if (settings.Get<ChannelSettings>().LogoVersion is null || !System.IO.File.Exists(File))
            return null;
        Span<byte> head = stackalloc byte[12];
        using var stream = System.IO.File.OpenRead(File);
        stream.ReadAtLeast(head, head.Length, false);
        return ContentType(head) is { } type ? (File, type) : null;
    }

    /// <summary>Returns false when the file is not a picture that browsers show.</summary>
    public async Task<bool> SaveAsync(byte[] picture)
    {
        if (picture.Length < 12 || ContentType(picture) is null)
            return false;
        await System.IO.File.WriteAllBytesAsync(File, picture);
        await settings.SaveAsync(settings.Get<ChannelSettings>() with { LogoVersion = Guid.NewGuid().ToString("N")[..8] });
        return true;
    }

    public async Task RemoveAsync()
    {
        await settings.SaveAsync(settings.Get<ChannelSettings>() with { LogoVersion = null });
        System.IO.File.Delete(File);
    }

    // Goes by the content, not the name. SVG is left out because it can carry scripts.
    private static string? ContentType(ReadOnlySpan<byte> head) =>
        head[0] == 0x89 && head[1..4].SequenceEqual("PNG"u8) ? "image/png"
        : head[0] == 0xFF && head[1] == 0xD8 ? "image/jpeg"
        : head.StartsWith("GIF8"u8) ? "image/gif"
        : head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;
}
