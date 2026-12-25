using System.Collections.Concurrent;

namespace Neox.Server.Storage;

public sealed class NobodyOnlineException() : InvalidOperationException("Nobody is logged in, so nothing is downloaded.");

/// <summary>
/// Knows who is logged in and has the site open. While nobody is, chunk downloads are refused,
/// and downloads that are still running are cancelled.
/// </summary>
public sealed class ActivityGate(TimeProvider time)
{
    /// <summary>Open pages report every 30 seconds, and browsers slow hidden tabs down to once a minute.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150);

    private readonly ConcurrentDictionary<int, DateTimeOffset> _lastSeen = new();
    private readonly Lock _lock = new();
    private CancellationTokenSource? _open;

    public int OnlineCount
    {
        get { Sweep(); return _lastSeen.Count; }
    }

    public bool IsOnline(int userId) =>
        _lastSeen.TryGetValue(userId, out var seen) && time.GetUtcNow() - seen < Timeout;

    public void Touch(int userId)
    {
        lock (_lock)
        {
            _lastSeen[userId] = time.GetUtcNow();
            _open ??= new CancellationTokenSource();
        }
    }

    public void Leave(int userId)
    {
        lock (_lock)
            _lastSeen.TryRemove(userId, out _);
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
            foreach (var id in _lastSeen.Keys.Where(id => !IsOnline(id)).ToList())
                _lastSeen.TryRemove(id, out _);
            if (_lastSeen.IsEmpty)
                (closed, _open) = (_open, null);
        }
        closed?.Cancel();
    }
}
