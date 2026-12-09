using Doorman.Core;

namespace Doorman.App.Services;

/// <summary>
/// The one place where a person's approve/deny answer reaches the broker, so every surface (dialog, notification,
/// "Em uso" screen) logs the same event. Thread-safe.
/// </summary>
public sealed class ApprovalDecisions
{
    private readonly IApprovalBroker _broker;
    private readonly IEventLog _events;

    public ApprovalDecisions(IApprovalBroker broker, IEventLog events)
    {
        _broker = broker;
        _events = events;
    }

    /// <summary>Resolves a pending request and logs the decision. False when it is no longer pending (already answered or expired).</summary>
    public bool Decide(Guid requestId, bool approved)
    {
        var request = _broker.Pending.FirstOrDefault(candidate => candidate.Id == requestId);
        if (request is null || !_broker.Resolve(requestId, approved))
        {
            return false;
        }

        _events.Add(approved ? AppEventType.ApprovalGranted : AppEventType.ApprovalDenied, request.ConnectionName);
        return true;
    }
}
