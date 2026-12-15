namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Holds approval requests while the gateway waits and lets the UI resolve them, and the grants that let similar
/// requests (<see cref="GrantScope"/>) run without asking until they expire. Grants live in memory only.
/// Events are raised outside the lock. Thread-safe.
/// </summary>
public sealed class ApprovalBroker : IApprovalBroker
{
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly List<PendingEntry> _pending = [];
    private readonly List<GrantEntry> _grants = [];

    /// <summary>Creates the broker. All expiry is measured with <paramref name="timeProvider"/>.</summary>
    public ApprovalBroker(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public IReadOnlyList<ApprovalRequest> Pending
    {
        get
        {
            lock (_gate)
            {
                return _pending.Select(entry => entry.Request).ToArray();
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<ApprovalRequest>? Requested;

    /// <inheritdoc />
    public event EventHandler? PendingChanged;

    /// <inheritdoc />
    /// <remarks>Also raised from a timer thread when a grant expires.</remarks>
    public event EventHandler? GrantsChanged;

    /// <inheritdoc />
    public IReadOnlyList<ApprovalGrant> Grants
    {
        get
        {
            var now = _timeProvider.GetUtcNow();
            lock (_gate)
            {
                return _grants
                    .Where(entry => entry.Grant.ExpiresAt > now)
                    .Select(entry => entry.Grant)
                    .OrderBy(grant => grant.ExpiresAt)
                    .ToArray();
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Matches by <see cref="GrantScope"/> equality, so the request must carry its analysed statements. Expiry is
    /// checked here against the clock, not left to the timer that removes the grant from the list.
    /// </remarks>
    public ApprovalGrant? FindGrant(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var scope = GrantScope.For(request);
        if (scope is null)
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            return _grants.Find(entry => entry.Grant.ExpiresAt > now && entry.Scope.Equals(scope))?.Grant;
        }
    }

    /// <inheritdoc />
    public bool Revoke(Guid grantId)
    {
        var now = _timeProvider.GetUtcNow();
        GrantEntry? removed;
        lock (_gate)
        {
            removed = _grants.Find(entry => entry.Grant.Id == grantId);
            if (removed is not null)
            {
                _grants.Remove(removed);
            }
        }

        if (removed is null)
        {
            return false;
        }

        removed.Timer?.Dispose();
        GrantsChanged?.Invoke(this, EventArgs.Empty);
        return removed.Grant.ExpiresAt > now;
    }

    /// <inheritdoc />
    public void RevokeAll()
    {
        GrantEntry[] removed;
        lock (_gate)
        {
            removed = [.. _grants];
            _grants.Clear();
        }

        foreach (var entry in removed)
        {
            entry.Timer?.Dispose();
        }

        if (removed.Length > 0)
        {
            GrantsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entry = new PendingEntry(request);
        lock (_gate)
        {
            _pending.Add(entry);
        }

        try
        {
            Requested?.Invoke(this, request);
            PendingChanged?.Invoke(this, EventArgs.Empty);

            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<ApprovalDecision>)state!).TrySetResult(ApprovalDecision.Cancelled),
                entry.Completion);

            var remaining = request.ExpiresAt - _timeProvider.GetUtcNow();
            using var expiryCts = new CancellationTokenSource();
            if (remaining <= TimeSpan.Zero)
            {
                entry.Completion.TrySetResult(ApprovalDecision.Expired);
            }
            else
            {
                _ = Task.Delay(remaining, _timeProvider, expiryCts.Token).ContinueWith(
                    static (task, state) =>
                    {
                        if (task.IsCompletedSuccessfully)
                        {
                            ((TaskCompletionSource<ApprovalDecision>)state!).TrySetResult(ApprovalDecision.Expired);
                        }
                    },
                    entry.Completion,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            try
            {
                return await entry.Completion.Task.ConfigureAwait(false);
            }
            finally
            {
                expiryCts.Cancel();
            }
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(entry);
            }

            PendingChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A grant is created only when the request is approved by this call (not already answered, expired or
    /// cancelled), <paramref name="grantFor"/> is positive and <see cref="GrantScope.Supports"/> the request;
    /// otherwise the request is just approved. A grant with the same scope as an existing one replaces it.
    /// </remarks>
    public bool Resolve(Guid requestId, bool approved, TimeSpan? grantFor = null)
    {
        PendingEntry? entry;
        lock (_gate)
        {
            entry = _pending.Find(candidate => candidate.Request.Id == requestId);
        }

        if (entry is null || !entry.Completion.TrySetResult(approved ? ApprovalDecision.Approved : ApprovalDecision.Denied))
        {
            return false;
        }

        if (approved && grantFor is { } duration && duration > TimeSpan.Zero && GrantScope.For(entry.Request) is { } scope)
        {
            AddGrant(entry.Request, scope, duration);
        }

        return true;
    }

    private void AddGrant(ApprovalRequest request, GrantScope scope, TimeSpan duration)
    {
        var grant = new ApprovalGrant
        {
            ClientId = scope.ClientId,
            ConnectionName = request.ConnectionName,
            Operations = scope.Operations,
            Objects = scope.Objects,
            ExpiresAt = _timeProvider.GetUtcNow() + duration,
        };
        var added = new GrantEntry(grant, scope);
        GrantEntry[] replaced;

        lock (_gate)
        {
            replaced = _grants.Where(entry => entry.Scope.Equals(scope)).ToArray();
            foreach (var entry in replaced)
            {
                _grants.Remove(entry);
            }

            _grants.Add(added);

            // Only keeps the list tidy for the UI; FindGrant checks the expiry itself. The callback takes the lock,
            // so it cannot run before the timer is stored.
            added.Timer = _timeProvider.CreateTimer(
                static state =>
                {
                    var (broker, entry) = ((ApprovalBroker, GrantEntry))state!;
                    broker.Expire(entry);
                },
                (this, added),
                duration,
                Timeout.InfiniteTimeSpan);
        }

        foreach (var entry in replaced)
        {
            entry.Timer?.Dispose();
        }

        GrantsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Expire(GrantEntry entry)
    {
        bool removed;
        lock (_gate)
        {
            removed = _grants.Remove(entry);
        }

        entry.Timer?.Dispose();
        if (removed)
        {
            GrantsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class PendingEntry(ApprovalRequest request)
    {
        public ApprovalRequest Request { get; } = request;

        public TaskCompletionSource<ApprovalDecision> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GrantEntry(ApprovalGrant grant, GrantScope scope)
    {
        public ApprovalGrant Grant { get; } = grant;

        public GrantScope Scope { get; } = scope;

        /// <summary>Removes the grant from the list when it expires. Set under the lock; disposed outside it.</summary>
        public ITimer? Timer { get; set; }
    }
}
