using System.Globalization;
using Doorman.App.ViewModels;
using Doorman.Core;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Doorman.App.Services;

/// <summary>
/// Windows notifications: pending approvals while the window is not in front, and, when the setting is on,
/// requests blocked by a rule. Button presses and body clicks are marshalled to the UI thread.
/// </summary>
internal sealed class ApprovalNotifier : IDisposable
{
    private const string ActionKey = "action";
    private const string IdKey = "id";
    private const string ApprovalGroup = "approvals";
    private const string BlockedGroup = "blocked";

    private readonly IApprovalBroker _broker;
    private readonly ApprovalDecisions _decisions;
    private readonly IHistoryRepository _history;
    private readonly ISettingsStore _settings;
    private readonly HashSet<Guid> _shown = [];
    private DispatcherQueue? _dispatcher;
    private bool _started;

    public ApprovalNotifier(IApprovalBroker broker, ApprovalDecisions decisions, IHistoryRepository history, ISettingsStore settings)
    {
        _broker = broker;
        _decisions = decisions;
        _history = history;
        _settings = settings;
    }

    /// <summary>Raised on the UI thread when the body of an approval notification is clicked (the window is already shown).</summary>
    public event EventHandler<Guid>? ApprovalBodyActivated;

    /// <summary>Registers the app for notifications and starts listening. Call once on the UI thread at startup.</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _broker.PendingChanged += OnPendingChanged;
        _history.Added += OnHistoryAdded;
        AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
        AppNotificationManager.Default.Register();
    }

    /// <summary>
    /// Shows a notification with Aprovar and Negar buttons for a request that is waiting, plus "Liberar parecidas"
    /// when the request can be granted.
    /// </summary>
    public void ShowApproval(ApprovalRequest request)
    {
        var operations = Formatting.OperationList(request.Operations).ToLower(Formatting.Culture);
        var id = TagFor(request.Id);
        var builder = new AppNotificationBuilder()
            .AddText(Loc.Get("Approvals", "NotificationTitle"))
            .AddText(Loc.Format("Approvals", "NotificationText", request.Client.Name, operations, request.ConnectionName));
        var preview = ApprovalItemViewModel.PreviewRowsText(request.PreviewAffectedRows);
        if (preview.Length > 0)
        {
            builder.AddText(preview);
        }

        // Never together with the preview (reads have none): a notification holds three lines of text.
        var estimate = ApprovalItemViewModel.EstimatedRowsText(request);
        if (estimate.Length > 0)
        {
            builder.AddText(estimate);
        }

        builder
            .AddButton(new AppNotificationButton(Loc.Get("Approvals", "ApproveButton"))
                .AddArgument(ActionKey, "approve")
                .AddArgument(IdKey, id))
            .AddButton(new AppNotificationButton(Loc.Get("Approvals", "DenyButton"))
                .AddArgument(ActionKey, "deny")
                .AddArgument(IdKey, id));
        if (_decisions.GrantMinutesFor(request) is > 0 and var minutes)
        {
            builder.AddButton(new AppNotificationButton(Loc.Format("Approvals", "NotificationApproveSimilar", minutes))
                .AddArgument(ActionKey, "approve-similar")
                .AddArgument(IdKey, id));
        }

        var notification = builder
            .AddArgument(IdKey, id)
            .SetTag(id)
            .SetGroup(ApprovalGroup)
            .BuildNotification();

        AppNotificationManager.Default.Show(notification);
        _shown.Add(request.Id);
    }

    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        _broker.PendingChanged -= OnPendingChanged;
        _history.Added -= OnHistoryAdded;
        AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
        AppNotificationManager.Default.Unregister();
    }

    private static string TagFor(Guid requestId) => requestId.ToString("N", CultureInfo.InvariantCulture);

    private void OnPendingChanged(object? sender, EventArgs e) => _dispatcher?.TryEnqueue(RemoveResolved);

    /// <summary>Removes the notifications of requests that were answered, expired or cancelled.</summary>
    private void RemoveResolved()
    {
        var pending = _broker.Pending.Select(request => request.Id).ToHashSet();
        foreach (var id in _shown.Where(id => !pending.Contains(id)).ToArray())
        {
            _shown.Remove(id);
            RemoveQuietly(TagFor(id));
        }
    }

    private static async void RemoveQuietly(string tag)
    {
        try
        {
            await AppNotificationManager.Default.RemoveByTagAsync(tag);
        }
        catch (InvalidOperationException)
        {
            // The notification was already dismissed by the user or by Windows.
        }
    }

    private void OnHistoryAdded(object? sender, HistoryEntry entry) => _dispatcher?.TryEnqueue(() => ShowBlocked(entry));

    private void ShowBlocked(HistoryEntry entry)
    {
        // The owner sees Console refusals on the Console page itself.
        if (entry.Outcome != RequestOutcome.Blocked || entry.Origin == RequestOrigin.Console || !_settings.Load().NotifyBlockedRequests)
        {
            return;
        }

        var connection = entry.ConnectionName ?? Loc.Get("Approvals", "UnknownConnection");
        var reason = entry.Reason is { } value ? Loc.Enum(value) : Formatting.Dash;
        var notification = new AppNotificationBuilder()
            .AddText(Loc.Format("Approvals", "BlockedText", entry.ClientName, connection, reason))
            .AddArgument(ActionKey, "open")
            .SetGroup(BlockedGroup)
            .BuildNotification();
        AppNotificationManager.Default.Show(notification);
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var arguments = args.Arguments;
        arguments.TryGetValue(ActionKey, out var action);
        Guid? id = arguments.TryGetValue(IdKey, out var text) && Guid.TryParse(text, out var parsed) ? parsed : null;
        _dispatcher?.TryEnqueue(() => Handle(action, id));
    }

    private void Handle(string? action, Guid? id)
    {
        if (id is { } requestId && action is "approve" or "deny" or "approve-similar")
        {
            _decisions.Decide(requestId, action != "deny", grantSimilar: action == "approve-similar");
            return;
        }

        App.Current.ShowWindow();
        if (id is { } bodyId)
        {
            ApprovalBodyActivated?.Invoke(this, bodyId);
        }
    }
}
