using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Neox.Server.Streaming;

namespace Neox.Server.Data;

public class User
{
    public int Id { get; set; }
    [MaxLength(64)] public required string Name { get; set; }
    public string PasswordHash { get; set; } = "";
    /// <summary>Changes with the password, which ends every other login of the user.</summary>
    public Guid Stamp { get; set; } = Guid.NewGuid();
    public bool IsAdmin { get; set; }
    /// <summary>The user wants watched chunks kept on the server for a while, so jumping is quick.</summary>
    public bool QuickJumps { get; set; }
    public bool ShowTvLogo { get; set; } = true;
    /// <summary>The secret part of the user's stream link for outside players. Null when they have no link.</summary>
    [MaxLength(64)] public string? StreamKey { get; set; }
    /// <summary>Which sound the stream link carries where a title has an original and an AAC copy.</summary>
    public StreamSound StreamSound { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A user who logged in on the site, on one browser. It ends at logout, or after a time without activity.</summary>
public class Login
{
    public Guid Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime LastActive { get; set; }
}

public class Series
{
    public int Id { get; set; }
    [MaxLength(200)] public required string Name { get; set; }
    public List<Media> Episodes { get; set; } = [];
}

/// <summary>A movie or an episode. The video itself stays in the storage.</summary>
public class Media
{
    public int Id { get; set; }
    /// <summary>Id from the manifest.</summary>
    [MaxLength(64)] public required string Key { get; set; }
    /// <summary>Folder in the storage, relative to the library's root folder.</summary>
    [MaxLength(400)] public required string Folder { get; set; }
    [MaxLength(300)] public required string Title { get; set; }
    public string? Description { get; set; }
    public int? Year { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public double DurationSeconds { get; set; }
    /// <summary>Shown in the video library. Titles that are only for TV have this off.</summary>
    public bool ShowInVod { get; set; } = true;
    public byte[]? Poster { get; set; }
    /// <summary>Filled in where a title is read without its poster and manifest, which are large.</summary>
    [NotMapped] public bool HasPoster { get; set; }
    public required string ManifestJson { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    public string FullTitle => Series is null ? Title : $"{Series.Name} S{Season:D2}E{Episode:D2} · {Title}";
}

public enum SlotKind { Series, Single, Repeat }

/// <summary>A place in the TV programme: these weekdays, or one date, at this time.</summary>
public class Slot
{
    public int Id { get; set; }
    public SlotKind Kind { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public int? MediaId { get; set; }
    public Media? Media { get; set; }
    /// <summary>For a repeat: shows again what this slot showed last.</summary>
    public int? RepeatOfId { get; set; }
    public Slot? RepeatOf { get; set; }

    /// <summary>Bit 0 is Monday, bit 6 is Sunday. Not used when <see cref="Date"/> is set.</summary>
    public int Days { get; set; }
    public DateOnly? Date { get; set; }
    public TimeOnly Time { get; set; }

    public int EpisodesPerAiring { get; set; } = 1;
    /// <summary>Start again with the first episode after the last one.</summary>
    public bool Loop { get; set; } = true;
    /// <summary>First episode for the slot. Null means the first of the series.</summary>
    public int? StartMediaId { get; set; }
    public Media? StartMedia { get; set; }
    /// <summary>Airings before this moment don't count when the next episode is picked.</summary>
    public DateTime CountFrom { get; set; } = DateTime.UtcNow;
}

/// <summary>One programme at one moment. Written a week ahead from the slots.</summary>
public class Airing
{
    public long Id { get; set; }
    public int? SlotId { get; set; }
    public Slot? Slot { get; set; }
    public int MediaId { get; set; }
    public Media Media { get; set; } = null!;
    /// <summary>When the slot itself starts. Later episodes of the same slot share it.</summary>
    public DateTime SlotStart { get; set; }
    public DateTime Start { get; set; }
    public double DurationSeconds { get; set; }
    public bool IsRepeat { get; set; }

    public DateTime End => Start.AddSeconds(DurationSeconds);
}

public enum DownloadReason { Playing, Ahead }

/// <summary>One chunk fetched from the storage.</summary>
public class DownloadLog
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public int? UserId { get; set; }
    [MaxLength(64)] public string UserName { get; set; } = "";
    public int? MediaId { get; set; }
    [MaxLength(500)] public string Title { get; set; } = "";
    [MaxLength(200)] public string File { get; set; } = "";
    public DownloadReason Reason { get; set; }
    /// <summary>The chunk was fetched for an outside player on the user's stream link.</summary>
    public bool ViaStreamLink { get; set; }
    public long Bytes { get; set; }
    public int Milliseconds { get; set; }
    public string? Error { get; set; }
}

public class Setting
{
    [Key, MaxLength(64)] public required string Name { get; set; }
    public required string Value { get; set; }
}
