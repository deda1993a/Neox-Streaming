using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Neox.Shared;

namespace Neox.Server.Data;

public enum LogoCorner { TopRight, TopLeft, BottomRight, BottomLeft }

public sealed record ChannelSettings
{
    public string Name { get; init; } = "Neox TV";
    public string TimeZone { get; init; } = TimeZoneInfo.Local.Id;
    public LogoCorner LogoCorner { get; init; } = LogoCorner.TopRight;
    public int LogoOpacity { get; init; } = 70;
    /// <summary>Changes with every upload, so browsers fetch the new picture. Null when there is no logo.</summary>
    public string? LogoVersion { get; init; }

    public TimeZoneInfo Zone => TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>The zone's name as browsers know it, such as Europe/Budapest.</summary>
    public string ZoneForBrowsers
    {
        get
        {
            var id = Zone.Id;
            return Zone.HasIanaId || !TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) ? id : iana;
        }
    }
}

public enum StorageKind { OneDrive, Folder }

public sealed record StorageSettings
{
    public StorageKind Kind { get; init; } = StorageKind.OneDrive;
    public string ClientId { get; init; } = "";
    public string Tenant { get; init; } = "common";
    public string OneDriveFolder { get; init; } = "Neox";
    public string LocalFolder { get; init; } = "";
}

public sealed record CacheSettings
{
    public double MaxGigabytes { get; init; } = 20;
    /// <summary>How long chunks stay for users with quick jumps on.</summary>
    public double KeepHours { get; init; } = 6;
    public int ChunksAhead { get; init; } = 4;
    public int QuickJumpChunksAhead { get; init; } = 40;
    public int LogDays { get; init; } = 90;
}

public sealed record AccessSettings
{
    public const double MinLoginHours = 0.25, MaxLoginHours = 720;

    /// <summary>Users may have a stream link for outside players, such as an IPTV app on a TV, VLC or Kodi.</summary>
    public bool StreamLinks { get; init; } = true;

    /// <summary>A login ends after this many hours without activity. Watching through a stream link counts as activity.</summary>
    public double LoginHours { get; init; } = 24;

    public TimeSpan LoginTime => TimeSpan.FromHours(Math.Clamp(LoginHours, MinLoginHours, MaxLoginHours));
}

/// <summary>Settings that the admin changes on the site, kept in the database.</summary>
public sealed class SettingsStore(IDbContextFactory<NeoxDb> factory)
{
    private readonly ConcurrentDictionary<string, object> _cache = new();

    public T Get<T>() where T : class, new() => (T)_cache.GetOrAdd(typeof(T).Name, name =>
    {
        using var db = factory.CreateDbContext();
        return db.Settings.Find(name) is { } row ? JsonSerializer.Deserialize<T>(row.Value) ?? new T() : new T();
    });

    public async Task SaveAsync<T>(T value, CancellationToken ct = default) where T : class, new()
    {
        await WriteAsync(typeof(T).Name, JsonSerializer.Serialize(value), ct);
        _cache[typeof(T).Name] = value;
    }

    public async Task<string?> ReadAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await db.Settings.FindAsync([name], ct))?.Value;
    }

    public async Task WriteAsync(string name, string? value, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Settings.FindAsync([name], ct);
        if (value is null)
        {
            if (row is not null)
                db.Settings.Remove(row);
        }
        else if (row is null)
            db.Settings.Add(new Setting { Name = name, Value = value });
        else
            row.Value = value;
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Keeps the OneDrive sign-in encrypted in the database.</summary>
public sealed class DatabaseTokenStore(SettingsStore settings, IDataProtectionProvider protection) : ITokenStore
{
    private const string Name = "OneDriveToken";
    private readonly IDataProtector _protector = protection.CreateProtector(Name);

    public async Task<string?> LoadAsync(CancellationToken ct)
    {
        if (await settings.ReadAsync(Name, ct) is not { } value)
            return null;
        try { return _protector.Unprotect(value); }
        catch (System.Security.Cryptography.CryptographicException) { return null; } // The keys in the data folder were lost.
    }

    public Task SaveAsync(string? refreshToken, CancellationToken ct) =>
        settings.WriteAsync(Name, refreshToken is null ? null : _protector.Protect(refreshToken), ct);
}
