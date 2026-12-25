using System.Collections.Concurrent;

namespace Neox.Server.Storage;

public sealed class NobodyOnlineException() : InvalidOperationException("Nobody is logged in, so nothing is downloaded.");

/// <summary>
/// Knows who is logged in and has the site open, or plays through their stream link. While nobody does,
/// chunk downloads are refused, and downloads that are still running are cancelled.
/// </summary>
public sealed class ActivityGate(TimeProvider time)
{
    /// <summary>Open pages report every 30 seconds, and browsers slow hidden tabs down to once a minute.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150);

    /// <summary>A player on a stream link asks for something every few seconds. A minute of silence means that it stopped.</summary>
    public static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<int, DateTimeOffset> _until = new();
    private readonly Lock _lock = new();
    private CancellationTokenSource? _open;

    public int OnlineCount
    {
        get { Sweep(); return _until.Count; }
    }

    public bool IsOnline(int userId) => _until.TryGetValue(userId, out var until) && time.GetUtcNow() < until;

    /// <summary>Notes that the user has the site open.</summary>
    public void Touch(int userId) => Touch(userId, Timeout);

    /// <summary>Notes that the user is there, and for how long that holds without another sign of them.</summary>
    public void Touch(int userId, TimeSpan stay)
    {
        lock (_lock)
        {
            var until = time.GetUtcNow() + stay;
            if (!_until.TryGetValue(userId, out var current) || until > current)
                _until[userId] = until;
            _open ??= new CancellationTokenSource();
        }
    }

    public void Leave(int userId)
    {
        lock (_lock)
            _until.TryRemove(userId, out _);
        Sweep();
    }

    /// <summary>Returns a token that is cancelled once nobody is online.</summary>
    public CancellationToken Enter()
    {
        Sweep();
        lock (_lock)
            return _open?.Token ?? throw new NobodyOnlineException();
    }

    /// <summary>Forgets users who haven't been seen for a while.</summary>
    public void Sweep()
    {
        CancellationTokenSource? closed = null;
        lock (_lock)
        {
            foreach (var id in _until.Keys.Where(id => !IsOnline(id)).ToList())
                _until.TryRemove(id, out _);
            if (_until.IsEmpty)
                (closed, _open) = (_open, null);
        }
        closed?.Cancel();
    }
}
