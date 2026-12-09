namespace Doorman.Gateway;

/// <summary>Sliding 60-second window of accepted requests per connection. Thread-safe.</summary>
internal sealed class RateLimiter(TimeProvider timeProvider)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _accepted = [];

    /// <summary>Records and accepts the request when fewer than <paramref name="maxRequests"/> were accepted in the window.</summary>
    public bool TryAcquire(Guid connectionId, int maxRequests)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_accepted.TryGetValue(connectionId, out var timestamps))
            {
                timestamps = new Queue<DateTimeOffset>();
                _accepted[connectionId] = timestamps;
            }

            while (timestamps.Count > 0 && now - timestamps.Peek() >= Window)
            {
                timestamps.Dequeue();
            }

            if (timestamps.Count >= maxRequests)
            {
                return false;
            }

            timestamps.Enqueue(now);
            return true;
        }
    }
}
