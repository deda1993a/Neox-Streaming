using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;

namespace Neox.Server.Services;

/// <summary>
/// Keeps track of who is logged in. A login starts when a user logs in on the site, ends when they log out,
/// and ends by itself after a time without activity. A stream link only works while its user has a login,
/// and watching through the link counts as activity.
/// </summary>
public sealed class Logins(IDbContextFactory<NeoxDb> factory, SettingsStore settings, TimeProvider time)
{
    private sealed class Session(int userId, DateTimeOffset lastActive)
    {
        public int UserId { get; } = userId;
        public DateTimeOffset LastActive { get; set; } = lastActive;
        public bool Changed { get; set; }
    }

    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly Dictionary<int, CancellationTokenSource> _watchers = [];
    private readonly Lock _lock = new();

    private TimeSpan Limit => settings.Get<AccessSettings>().LoginTime;

    /// <summary>The number of users with a login.</summary>
    public int UserCount
    {
        get
        {
            var now = time.GetUtcNow();
            lock (_lock)
                return _sessions.Values.Where(s => IsLive(s, now)).Select(s => s.UserId).Distinct().Count();
        }
    }

    /// <summary>Reads the logins that were there when the server stopped.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.Logins.AsNoTracking().ToListAsync(ct);
        lock (_lock)
        {
            foreach (var row in rows)
                _sessions[row.Id] = new Session(row.UserId, new DateTimeOffset(DateTime.SpecifyKind(row.LastActive, DateTimeKind.Utc)));
        }
    }

    public async Task<Guid> StartAsync(int userId, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Logins.Add(new Login { Id = id, UserId = userId, CreatedAt = now.UtcDateTime, LastActive = now.UtcDateTime });
        await db.SaveChangesAsync(ct);
        lock (_lock)
            _sessions[id] = new Session(userId, now);
        return id;
    }

    /// <summary>Notes activity on a login. False when the login is over.</summary>
    public bool Touch(Guid id, int userId)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_sessions.TryGetValue(id, out var session) || session.UserId != userId || !IsLive(session, now))
                return false;
            session.LastActive = now;
            session.Changed = true;
            return true;
        }
    }

    public bool IsLoggedIn(int userId)
    {
        var now = time.GetUtcNow();
        lock (_lock)
            return _sessions.Values.Any(s => s.UserId == userId && IsLive(s, now));
    }

    /// <summary>Notes that the user watches through their stream link. False when they have no login.</summary>
    public bool TouchUser(int userId)
    {
        var now = time.GetUtcNow();
        var any = false;
        lock (_lock)
        {
            foreach (var session in _sessions.Values.Where(s => s.UserId == userId && IsLive(s, now)))
            {
                session.LastActive = now;
                session.Changed = true;
                any = true;
            }
        }
        return any;
    }

    /// <summary>A token that is cancelled the moment the user has no login left.</summary>
    public CancellationToken Watch(int userId)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_sessions.Values.Any(s => s.UserId == userId && IsLive(s, now)))
                return new CancellationToken(true);
            if (!_watchers.TryGetValue(userId, out var source))
                _watchers[userId] = source = new CancellationTokenSource();
            return source.Token;
        }
    }

    /// <summary>Ends one login, as logging out does.</summary>
    public async Task EndAsync(Guid id, CancellationToken ct = default)
    {
        Remove(s => s.Key == id);
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Logins.Where(l => l.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>Ends every login of a user, as a new password does.</summary>
    public async Task EndAllAsync(int userId, CancellationToken ct = default)
    {
        Remove(s => s.Value.UserId == userId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Logins.Where(l => l.UserId == userId).ExecuteDeleteAsync(ct);
    }

    /// <summary>Ends the logins whose time is up, and writes down when the others were last active.</summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        List<Guid> expired;
        List<(Guid Id, DateTime At)> changed;
        lock (_lock)
        {
            expired = _sessions.Where(s => !IsLive(s.Value, now)).Select(s => s.Key).ToList();
            changed = _sessions.Where(s => s.Value.Changed && IsLive(s.Value, now)).Select(s => (s.Key, s.Value.LastActive.UtcDateTime)).ToList();
            foreach (var session in _sessions.Values)
                session.Changed = false;
        }
        if (expired.Count > 0)
            Remove(s => expired.Contains(s.Key));
        if (expired.Count == 0 && changed.Count == 0)
            return;
        await using var db = await factory.CreateDbContextAsync(ct);
        if (expired.Count > 0)
            await db.Logins.Where(l => expired.Contains(l.Id)).ExecuteDeleteAsync(ct);
        foreach (var (id, at) in changed)
            await db.Logins.Where(l => l.Id == id).ExecuteUpdateAsync(l => l.SetProperty(x => x.LastActive, at), ct);
    }

    private bool IsLive(Session session, DateTimeOffset now) => now - session.LastActive < Limit;

    private void Remove(Func<KeyValuePair<Guid, Session>, bool> which)
    {
        var now = time.GetUtcNow();
        var ended = new List<CancellationTokenSource>();
        lock (_lock)
        {
            var users = new HashSet<int>();
            foreach (var session in _sessions.Where(which).ToList())
            {
                _sessions.Remove(session.Key);
                users.Add(session.Value.UserId);
            }
            // Whoever waits on a user who has no login left is told at once.
            foreach (var user in users.Where(u => !_sessions.Values.Any(s => s.UserId == u && IsLive(s, now))))
            {
                if (_watchers.Remove(user, out var source))
                    ended.Add(source);
            }
        }
        foreach (var source in ended)
            source.Cancel();
    }
}
