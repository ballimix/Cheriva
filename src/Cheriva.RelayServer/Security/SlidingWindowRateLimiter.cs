using System.Collections.Concurrent;

namespace Cheriva.RelayServer.Security;

/// <summary>
/// Sliding-window rate limiter to protect authentication and pairing endpoints from brute-force attempts.
/// </summary>
public sealed class SlidingWindowRateLimiter
{
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _buckets = new();
    private readonly int _maxRequests;
    private readonly TimeSpan _window;

    public SlidingWindowRateLimiter(int maxRequests = 10, TimeSpan? window = null)
    {
        _maxRequests = maxRequests;
        _window = window ?? TimeSpan.FromMinutes(1);
    }

    public bool IsAllowed(string key)
    {
        var now = DateTimeOffset.UtcNow;
        var queue = _buckets.GetOrAdd(key, _ => new Queue<DateTimeOffset>());

        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > _window)
                queue.Dequeue();

            if (queue.Count >= _maxRequests)
                return false;

            queue.Enqueue(now);
            return true;
        }
    }
}
