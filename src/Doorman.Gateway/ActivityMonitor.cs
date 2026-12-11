namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Tracks client sessions and running queries for the "Em uso" screen. Thread-safe.
/// <see cref="Changed"/> is raised on every change; events are raised outside the lock.
/// </summary>
public sealed class ActivityMonitor : IActivityMonitor
{
    private static readonly TimeSpan SessionWindow = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, RunningEntry> _running = [];

    /// <summary>Creates the monitor. All timestamps come from <paramref name="timeProvider"/>.</summary>
    public ActivityMonitor(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public IReadOnlyList<RunningQuery> Running
    {
        get
        {
            lock (_gate)
            {
                return _running.Values
                    .Where(entry => !entry.IsCancelled)
                    .Select(entry => entry.Query)
                    .OrderBy(query => query.StartedAt)
                    .ToArray();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ClientSession> Sessions
    {
        get
        {
            var threshold = _timeProvider.GetUtcNow() - SessionWindow;
            lock (_gate)
            {
                return _sessions.Values
                    .Where(session => session.LastSeenAt >= threshold)
                    .OrderByDescending(session => session.LastSeenAt)
                    .ToArray();
            }
        }
    }

    /// <inheritdoc />
    public void RecordClientActivity(ClientContext client)
    {
        ArgumentNullException.ThrowIfNull(client);

        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_sessions.TryGetValue(client.SessionKey, out var existing))
            {
                _sessions[client.SessionKey] = existing with
                {
                    Client = client,
                    LastSeenAt = now,
                    RequestCount = existing.RequestCount + 1,
                };
            }
            else
            {
                _sessions[client.SessionKey] = new ClientSession
                {
                    SessionKey = client.SessionKey,
                    Client = client,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                    RequestCount = 1,
                };
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public IDisposable BeginQuery(RunningQuery query, CancellationTokenSource cancellation)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cancellation);

        lock (_gate)
        {
            _running[query.Id] = new RunningEntry(query, cancellation);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return new Registration(this, query.Id);
    }

    /// <inheritdoc />
    public bool Cancel(Guid runningQueryId)
    {
        bool cancelled;
        lock (_gate)
        {
            // Cancel is called under the lock so the caller cannot dispose the CTS in between.
            if (!_running.TryGetValue(runningQueryId, out var entry) || entry.IsCancelled)
            {
                return false;
            }

            entry.IsCancelled = true;
            entry.Cancellation.Cancel();
            cancelled = true;
        }

        if (cancelled)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return cancelled;
    }

    /// <inheritdoc />
    public void SetState(Guid runningQueryId, RunningQueryState state)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_running.TryGetValue(runningQueryId, out var entry) && entry.Query.State != state)
            {
                entry.Query = entry.Query with { State = state };
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Remove(Guid runningQueryId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _running.Remove(runningQueryId);
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class RunningEntry(RunningQuery query, CancellationTokenSource cancellation)
    {
        public RunningQuery Query { get; set; } = query;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public bool IsCancelled { get; set; }
    }

    private sealed class Registration(ActivityMonitor owner, Guid runningQueryId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(runningQueryId);
            }
        }
    }
}
