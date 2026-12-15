namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Keeps approval grants within their bounds: creates them only while the vault is unlocked and Doorman is not
/// paused, ends all of them when the vault locks or Doorman pauses (and on exit, through <see cref="RevokeAll"/>),
/// and records <see cref="AppEventType.GrantCreated"/> / <see cref="AppEventType.GrantRevoked"/> with the connection
/// name as subject, never SQL or values. A grant that simply runs out is not logged. Thread-safe.
/// </summary>
public sealed class GrantKeeper : IDisposable
{
    private readonly IApprovalBroker _broker;
    private readonly IVault _vault;
    private readonly IGatewayControl _control;
    private readonly IEventLog _events;
    private int _started;

    /// <summary>Creates the keeper. Nothing is watched until <see cref="Start"/>.</summary>
    public GrantKeeper(IApprovalBroker broker, IVault vault, IGatewayControl control, IEventLog events)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(events);

        _broker = broker;
        _vault = vault;
        _control = control;
        _events = events;
    }

    /// <summary>True when a new grant may be created: the vault is unlocked and Doorman is not paused.</summary>
    public bool AllowsGrants => _vault.State == VaultState.Unlocked && !_control.IsPaused;

    /// <summary>Starts watching the vault and the pause switch. Ends any grant at once when they already forbid grants.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _vault.StateChanged += OnStateChanged;
        _control.Changed += OnStateChanged;
        EnforceState();
    }

    /// <summary>
    /// Approves a pending request and lets similar requests (<see cref="GrantScope"/>) run without asking for
    /// <paramref name="duration"/>. When a grant is not allowed (vault locked, Doorman paused, request that cannot be
    /// granted) the request is just approved. Logs <see cref="AppEventType.ApprovalGranted"/>, then
    /// <see cref="AppEventType.GrantCreated"/> when a grant was created.
    /// </summary>
    /// <returns>False when the request is no longer pending (already answered, expired or cancelled).</returns>
    public bool ApproveWithGrant(ApprovalRequest request, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(request);

        TimeSpan? grantFor = duration > TimeSpan.Zero && AllowsGrants && GrantScope.Supports(request) ? duration : null;
        if (!_broker.Resolve(request.Id, approved: true, grantFor))
        {
            return false;
        }

        _events.Add(AppEventType.ApprovalGranted, request.ConnectionName);
        if (grantFor is not null && _broker.FindGrant(request) is not null)
        {
            _events.Add(AppEventType.GrantCreated, request.ConnectionName);

            // The vault may have locked, or Doorman paused, while this answer was being given.
            EnforceState();
        }

        return true;
    }

    /// <summary>Ends one grant ("Revogar" on Em uso). False when it no longer exists or had already expired.</summary>
    public bool Revoke(Guid grantId)
    {
        var grant = _broker.Grants.FirstOrDefault(candidate => candidate.Id == grantId);
        if (!_broker.Revoke(grantId))
        {
            return false;
        }

        _events.Add(AppEventType.GrantRevoked, grant?.ConnectionName);
        return true;
    }

    /// <summary>Ends every grant, logging each one that was still active.</summary>
    public void RevokeAll()
    {
        foreach (var grant in _broker.Grants)
        {
            if (_broker.Revoke(grant.Id))
            {
                _events.Add(AppEventType.GrantRevoked, grant.ConnectionName);
            }
        }

        // Expired leftovers, and anything added meanwhile.
        _broker.RevokeAll();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        _vault.StateChanged -= OnStateChanged;
        _control.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => EnforceState();

    private void EnforceState()
    {
        if (!AllowsGrants)
        {
            RevokeAll();
        }
    }
}
