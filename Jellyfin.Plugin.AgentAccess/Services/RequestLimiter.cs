using System.Collections.Concurrent;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Per-token request limits and per-address lockouts after wrong tokens. In memory only: a restart clears them.
/// </summary>
public class RequestLimiter
{
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<Guid, Queue<DateTime>> _hits = new();
    private readonly ConcurrentDictionary<string, Failures> _failures = new();

    /// <summary>Counts a request for a token. False when it's over its per-minute limit.</summary>
    public bool TryHit(Guid tokenId, int perMinute)
    {
        var now = DateTime.UtcNow;
        var q = _hits.GetOrAdd(tokenId, _ => new Queue<DateTime>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1))
            {
                q.Dequeue();
            }

            if (q.Count >= perMinute)
            {
                return false;
            }

            q.Enqueue(now);
            return true;
        }
    }

    public bool IsLockedOut(string address)
    {
        if (!_failures.TryGetValue(address, out var f))
        {
            return false;
        }

        lock (f)
        {
            return f.LockedUntil > DateTime.UtcNow;
        }
    }

    /// <summary>Counts a wrong token from an address. True when that just locked the address out.</summary>
    public bool Fail(string address, int maxFailures)
    {
        var now = DateTime.UtcNow;
        var f = _failures.GetOrAdd(address, _ => new Failures());
        lock (f)
        {
            f.Times.RemoveAll(t => now - t > FailureWindow);
            f.Times.Add(now);
            if (f.Times.Count >= Math.Max(1, maxFailures))
            {
                f.Times.Clear();
                f.LockedUntil = now + LockoutTime;
                return true;
            }

            return false;
        }
    }

    private sealed class Failures
    {
        public List<DateTime> Times { get; } = new();

        public DateTime LockedUntil { get; set; }
    }
}
