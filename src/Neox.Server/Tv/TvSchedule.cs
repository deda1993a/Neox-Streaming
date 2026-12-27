using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;

namespace Neox.Server.Tv;

public sealed record GuideEntry(Airing Airing, DateTime End)
{
    /// <summary>The next programme starts before this one is over.</summary>
    public bool IsCut => End < Airing.End;
}

/// <summary>The programme guide, as far as the channel for outside players needs it.</summary>
public interface IGuide
{
    /// <summary>The programmes that are on between two moments, in order.</summary>
    Task<List<GuideEntry>> GuideAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// What is on at a moment, if anything, and the programmes that follow it, in order: at most <paramref name="count"/> in all.
    /// A programme that another one cuts off before it starts is left out.
    /// </summary>
    async Task<List<GuideEntry>> FromAsync(DateTime at, int count, CancellationToken ct = default) =>
        (await GuideAsync(at, at.AddDays(8), ct)).Where(e => e.End > at && e.End > e.Airing.Start).Take(count).ToList();
}

/// <summary>Keeps the programme written a week ahead and says what is on.</summary>
public sealed class TvSchedule(IDbContextFactory<NeoxDb> factory, SettingsStore settings, TimeProvider time) : IGuide
{
    private const string WrittenUntil = "ScheduleWrittenUntil";
    private static readonly TimeSpan Ahead = TimeSpan.FromDays(8);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTime _writtenUntil;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Call after slots, episodes or the time zone changed. What is on right now stays.</summary>
    public async Task RebuildAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var now = Now;
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Airings.Where(a => a.SlotStart > now || (a.SlotId == null && a.Start > now)).ExecuteDeleteAsync(ct);
            await ExtendAsync(db, now, now, ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>What is on at this moment, or null, and what follows.</summary>
    public async Task<(GuideEntry? Current, GuideEntry? Next)> NowAsync(CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        var now = Now;
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.Airings.AsNoTracking();
        var current = await Lean(query.Where(a => a.Start <= now).OrderByDescending(a => a.Start).ThenByDescending(a => a.Id)).FirstOrDefaultAsync(ct);
        var next = await Lean(query.Where(a => a.Start > now).OrderBy(a => a.Start).ThenByDescending(a => a.Id).Take(2)).ToListAsync(ct);
        var entries = WithEnds([.. current is null ? [] : new[] { current }, .. next]);
        return (entries.FirstOrDefault(e => e.Airing.Start <= now && e.End > now), entries.FirstOrDefault(e => e.Airing.Start > now));
    }

    public async Task<List<GuideEntry>> FromAsync(DateTime at, int count, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.Airings.AsNoTracking();
        // The programme that began last, which may still be on, and the ones after it.
        // One more is read than is asked for: it says when the last of them ends.
        var began = await Lean(query.Where(a => a.Start <= at).OrderByDescending(a => a.Start).ThenByDescending(a => a.Id)).FirstOrDefaultAsync(ct);
        var follow = await Lean(query.Where(a => a.Start > at).OrderBy(a => a.Start).ThenBy(a => a.Id).Take(count + 1)).ToListAsync(ct);
        return WithEnds([.. began is null ? [] : new[] { began }, .. follow])
            .Where(e => e.End > at && e.End > e.Airing.Start).Take(count).ToList();
    }

    public async Task<List<GuideEntry>> GuideAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var airings = await Lean(db.Airings.AsNoTracking()
            .Where(a => a.Start >= from.AddDays(-1) && a.Start < to.AddDays(1))
            .OrderBy(a => a.Start).ThenBy(a => a.Id)).ToListAsync(ct);
        return WithEnds(airings).Where(e => e.End > from && e.Airing.Start < to).ToList();
    }

    /// <summary>
    /// Reads programmes with their title and series, but without the poster and the manifest of the title.
    /// Those are large, and the guide is read often.
    /// </summary>
    private static IQueryable<Airing> Lean(IQueryable<Airing> airings) => airings.Select(a => new Airing
    {
        Id = a.Id,
        SlotId = a.SlotId,
        MediaId = a.MediaId,
        SlotStart = a.SlotStart,
        Start = a.Start,
        DurationSeconds = a.DurationSeconds,
        IsRepeat = a.IsRepeat,
        Media = new Media
        {
            Id = a.Media.Id,
            Key = a.Media.Key,
            Folder = a.Media.Folder,
            Title = a.Media.Title,
            Description = a.Media.Description,
            Year = a.Media.Year,
            SeriesId = a.Media.SeriesId,
            Series = a.Media.Series,
            Season = a.Media.Season,
            Episode = a.Media.Episode,
            DurationSeconds = a.Media.DurationSeconds,
            ShowInVod = a.Media.ShowInVod,
            AddedAt = a.Media.AddedAt,
            HasPoster = a.Media.Poster != null,
            ManifestJson = "",
        },
    });

    /// <summary>A programme that starts on time cuts off the one before it.</summary>
    private static List<GuideEntry> WithEnds(List<Airing> airings) =>
        airings.Select((a, i) => new GuideEntry(a, i + 1 < airings.Count && airings[i + 1].Start < a.End ? airings[i + 1].Start : a.End)).ToList();

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_writtenUntil > Now.AddDays(7))
            return;
        await _lock.WaitAsync(ct);
        try
        {
            var now = Now;
            if (_writtenUntil == default && await settings.ReadAsync(WrittenUntil, ct) is { } text)
                _writtenUntil = DateTime.Parse(text, null, System.Globalization.DateTimeStyles.RoundtripKind);
            if (_writtenUntil > now.AddDays(7))
                return;
            await using var db = await factory.CreateDbContextAsync(ct);
            // Days that passed unseen are filled in too, so a series moves on even if the server was off.
            await ExtendAsync(db, _writtenUntil == default ? now : _writtenUntil, now, ct);
        }
        finally { _lock.Release(); }
    }

    private async Task ExtendAsync(NeoxDb db, DateTime after, DateTime now, CancellationToken ct)
    {
        var until = now + Ahead;
        var slots = await db.Slots.AsNoTracking().ToListAsync(ct);
        var media = await db.Media.AsNoTracking()
            .OrderBy(m => m.Season).ThenBy(m => m.Episode).ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.SeriesId, m.DurationSeconds }).ToListAsync(ct);
        var episodes = media.Where(m => m.SeriesId != null).GroupBy(m => m.SeriesId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Episode>)g.Select(m => new Episode(m.Id, m.DurationSeconds)).ToList());

        // The last showing of each slot is all the history that is needed.
        var last = db.Airings.Where(a => a.SlotId != null).GroupBy(a => a.SlotId).Select(g => new { SlotId = g.Key, At = g.Max(a => a.SlotStart) });
        var history = await db.Airings.AsNoTracking()
            .Join(last, a => new { a.SlotId, At = a.SlotStart }, l => new { l.SlotId, l.At }, (a, _) => a).ToListAsync(ct);

        db.Airings.AddRange(ScheduleBuilder.Build(slots, episodes, media.ToDictionary(m => m.Id, m => m.DurationSeconds),
            history, after, until, settings.Get<ChannelSettings>().Zone));
        await db.SaveChangesAsync(ct);
        await settings.WriteAsync(WrittenUntil, until.ToString("O"), ct);
        _writtenUntil = until;
    }
}
