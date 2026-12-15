using Doorman.Core;
using Doorman.Gateway;

namespace Doorman.App.Services;

/// <summary>
/// The one place where a person's approve/deny answer reaches the broker, so every surface (dialog, notification,
/// "Em uso" screen) logs the same events. "Aprovar e liberar parecidas" goes through <see cref="GrantKeeper"/>, which
/// refuses grants while the vault is locked or Doorman is paused. Thread-safe.
/// </summary>
public sealed class ApprovalDecisions
{
    private readonly IApprovalBroker _broker;
    private readonly GrantKeeper _grants;
    private readonly ISettingsStore _settings;
    private readonly IEventLog _events;

    public ApprovalDecisions(IApprovalBroker broker, GrantKeeper grants, ISettingsStore settings, IEventLog events)
    {
        _broker = broker;
        _grants = grants;
        _settings = settings;
        _events = events;
    }

    /// <summary>
    /// Minutes offered by "Aprovar e liberar parecidas" for <paramref name="request"/> (<see cref="AppSettings.GrantMinutes"/>);
    /// 0 when the request can never be covered by a grant (<see cref="GrantScope"/>), so the option is hidden.
    /// </summary>
    public int GrantMinutesFor(ApprovalRequest request) =>
        GrantScope.Supports(request) ? Math.Max(0, _settings.Load().GrantMinutes) : 0;

    /// <summary>
    /// Resolves a pending request and logs the decision. With <paramref name="grantSimilar"/>, an approval also lets
    /// similar requests run without asking for <see cref="AppSettings.GrantMinutes"/> minutes, when allowed.
    /// False when it is no longer pending (already answered or expired).
    /// </summary>
    public bool Decide(Guid requestId, bool approved, bool grantSimilar = false)
    {
        var request = _broker.Pending.FirstOrDefault(candidate => candidate.Id == requestId);
        if (request is null)
        {
            return false;
        }

        if (approved && grantSimilar && GrantMinutesFor(request) is > 0 and var minutes)
        {
            // Logs the approval and the grant itself.
            return _grants.ApproveWithGrant(request, TimeSpan.FromMinutes(minutes));
        }

        if (!_broker.Resolve(requestId, approved))
        {
            return false;
        }

        _events.Add(approved ? AppEventType.ApprovalGranted : AppEventType.ApprovalDenied, request.ConnectionName);
        return true;
    }

    /// <summary>Ends a grant ("Revogar" on Em uso) and logs it. False when it no longer exists.</summary>
    public bool Revoke(Guid grantId) => _grants.Revoke(grantId);
}
