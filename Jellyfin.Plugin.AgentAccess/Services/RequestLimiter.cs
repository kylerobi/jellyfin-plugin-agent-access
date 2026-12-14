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

    /// <summary>
    /// IPv6 addresses are counted per /64, the block one home or server usually gets; otherwise one caller could try a
    /// new address for every guess.
    /// </summary>
    public static string Key(string address)
    {
        if (System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6)
        {
            var b = ip.GetAddressBytes();
            Array.Clear(b, 8, 8);
            return new System.Net.IPAddress(b) + "/64";
        }

        return address;
    }

    public bool IsLockedOut(string address)
    {
        address = Key(address);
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
        address = Key(address);
        if (_failures.Count > 10000)
        {
            Prune(now);
        }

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

    // Forgets addresses with no recent failures and no lockout, so memory can't grow without end.
    private void Prune(DateTime now)
    {
        foreach (var (key, f) in _failures)
        {
            lock (f)
            {
                if (f.LockedUntil <= now && f.Times.All(t => now - t > FailureWindow))
                {
                    _failures.TryRemove(key, out _);
                }
            }
        }
    }

    private sealed class Failures
    {
        public List<DateTime> Times { get; } = new();

        public DateTime LockedUntil { get; set; }
    }
}
