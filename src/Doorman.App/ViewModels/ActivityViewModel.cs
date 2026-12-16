using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Em uso screen: pending approvals (with Aprovar/Negar and, when possible, Aprovar e liberar
/// parecidas), active grants (with Revogar), running queries (with Cancelar) and the connected clients. Countdowns
/// and elapsed times tick once a second while the screen is open.
/// </summary>
public sealed partial class ActivityViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan ClockInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);

    private readonly IApprovalBroker _approvals;
    private readonly IActivityMonitor _monitor;
    private readonly ApprovalDecisions _decisions;
    private readonly IClientRepository _clients;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private readonly ThrottledAction _throttle;
    private readonly DispatcherQueueTimer _clock;

    public ActivityViewModel(
        IApprovalBroker approvals, IActivityMonitor monitor, ApprovalDecisions decisions, IClientRepository clients, TimeProvider time)
    {
        _approvals = approvals;
        _monitor = monitor;
        _decisions = decisions;
        _clients = clients;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _throttle = new ThrottledAction(_dispatcher, RefreshInterval, Reload);

        _approvals.PendingChanged += OnChanged;
        _approvals.GrantsChanged += OnChanged;
        _monitor.Changed += OnChanged;

        _clock = _dispatcher.CreateTimer();
        _clock.Interval = ClockInterval;
        _clock.Tick += (_, _) => Tick();
        _clock.Start();

        Reload();
    }

    public ObservableCollection<ApprovalItemViewModel> Pending { get; } = [];

    public ObservableCollection<GrantItemViewModel> Grants { get; } = [];

    public ObservableCollection<RunningQueryItemViewModel> Running { get; } = [];

    public ObservableCollection<ClientSessionItemViewModel> Sessions { get; } = [];

    [ObservableProperty]
    public partial bool HasPending { get; set; }

    [ObservableProperty]
    public partial bool HasGrants { get; set; }

    [ObservableProperty]
    public partial bool HasRunning { get; set; }

    [ObservableProperty]
    public partial bool HasSessions { get; set; }

    /// <summary>Rebuilds the lists from the broker and the monitor, keeping the cards that are still present.</summary>
    public void Reload()
    {
        var now = _time.GetUtcNow();

        CollectionSync.Sync<ApprovalRequest, ApprovalItemViewModel>(
            Pending,
            _approvals.Pending,
            request => request.Id,
            item => item.Id,
            request => new ApprovalItemViewModel(
                request,
                (id, approved) => _decisions.Decide(id, approved),
                _decisions.GrantMinutesFor(request),
                id => _decisions.Decide(id, approved: true, grantSimilar: true)),
            (item, _) => item.Refresh(now));

        CollectionSync.Sync<ApprovalGrant, GrantItemViewModel>(
            Grants,
            _approvals.Grants,
            grant => grant.Id,
            item => item.Id,
            grant => new GrantItemViewModel(grant, ClientName(grant), id => _decisions.Revoke(id)),
            (item, _) => item.Refresh(now));

        CollectionSync.Sync<RunningQuery, RunningQueryItemViewModel>(
            Running,
            // A query waiting in write preview is already the pending approval card: never listed twice.
            _monitor.Running.Where(query => query.State == RunningQueryState.Running).ToList(),
            query => query.Id,
            item => item.Id,
            query => new RunningQueryItemViewModel(query, CancelRunning),
            (item, _) => item.Refresh(now));

        Sessions.Clear();
        foreach (var session in _monitor.Sessions)
        {
            Sessions.Add(new ClientSessionItemViewModel(session, now));
        }

        HasPending = Pending.Count > 0;
        HasGrants = Grants.Count > 0;
        HasRunning = Running.Count > 0;
        HasSessions = Sessions.Count > 0;
    }

    public void Dispose()
    {
        _approvals.PendingChanged -= OnChanged;
        _approvals.GrantsChanged -= OnChanged;
        _monitor.Changed -= OnChanged;
        _clock.Stop();
        _throttle.Stop();
    }

    private void OnChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(_throttle.Schedule);

    private void Tick()
    {
        var now = _time.GetUtcNow();
        foreach (var item in Pending)
        {
            item.Refresh(now);
        }

        foreach (var item in Grants)
        {
            item.Refresh(now);
        }

        foreach (var item in Running)
        {
            item.Refresh(now);
        }

        foreach (var session in Sessions)
        {
            session.Refresh(now);
        }
    }

    private void CancelRunning(Guid runningQueryId) => _monitor.Cancel(runningQueryId);

    /// <summary>Grants belong to registered clients only; a client deleted meanwhile shows as a dash.</summary>
    private string ClientName(ApprovalGrant grant) =>
        grant.ClientId is { } id && _clients.GetById(id) is { } client ? client.Name : Formatting.Dash;
}
