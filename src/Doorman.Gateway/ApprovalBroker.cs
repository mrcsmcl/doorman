namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Holds approval requests while the gateway waits and lets the UI resolve them.
/// Events are raised outside the lock. Thread-safe.
/// </summary>
public sealed class ApprovalBroker : IApprovalBroker
{
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly List<PendingEntry> _pending = [];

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
    /// <remarks>Never raised yet: grants are not implemented.</remarks>
    public event EventHandler? GrantsChanged
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    /// <remarks>Always empty until grants are implemented.</remarks>
    public IReadOnlyList<ApprovalGrant> Grants => [];

    /// <inheritdoc />
    public ApprovalGrant? FindGrant(ApprovalRequest request) => null;

    /// <inheritdoc />
    public bool Revoke(Guid grantId) => false;

    /// <inheritdoc />
    public void RevokeAll()
    {
        // Grants are not implemented yet.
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
    /// <remarks><paramref name="grantFor"/> is ignored until grants are implemented.</remarks>
    public bool Resolve(Guid requestId, bool approved, TimeSpan? grantFor = null)
    {
        TaskCompletionSource<ApprovalDecision>? completion = null;
        lock (_gate)
        {
            var entry = _pending.Find(candidate => candidate.Request.Id == requestId);
            completion = entry?.Completion;
        }

        return completion is not null
            && completion.TrySetResult(approved ? ApprovalDecision.Approved : ApprovalDecision.Denied);
    }

    private sealed class PendingEntry(ApprovalRequest request)
    {
        public ApprovalRequest Request { get; } = request;

        public TaskCompletionSource<ApprovalDecision> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
