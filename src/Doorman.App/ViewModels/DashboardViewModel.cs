using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Painel: status cards, today's numbers, the 24-hour chart and the latest requests. Cards are
/// refreshed on their own events; the numbers and the chart come from the history, read off the UI thread and
/// throttled to one refresh every two seconds.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    /// <summary>Height of the bar area of the chart, in DIP.</summary>
    public const double ChartHeight = 150;

    private const int RecentCount = 10;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClockInterval = TimeSpan.FromSeconds(60);

    private readonly IVault _vault;
    private readonly IMcpServer _server;
    private readonly IActivityMonitor _monitor;
    private readonly IApprovalBroker _approvals;
    private readonly IHistoryRepository _history;
    private readonly ISettingsStore _settings;
    private readonly IConnectionRepository _connections;
    private readonly AppStatusViewModel _status;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private readonly ThrottledAction _throttle;
    private readonly DispatcherQueueTimer _clock;
    private int _version;

    public DashboardViewModel(
        IVault vault,
        IMcpServer server,
        IActivityMonitor monitor,
        IApprovalBroker approvals,
        IHistoryRepository history,
        ISettingsStore settings,
        IConnectionRepository connections,
        AppStatusViewModel status,
        TimeProvider time)
    {
        _vault = vault;
        _server = server;
        _monitor = monitor;
        _approvals = approvals;
        _history = history;
        _settings = settings;
        _connections = connections;
        _status = status;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _throttle = new ThrottledAction(_dispatcher, RefreshInterval, () => _ = RefreshAsync());

        _history.Added += OnHistoryAdded;
        _monitor.Changed += OnActivityChanged;
        _approvals.PendingChanged += OnCardsChanged;
        _server.StateChanged += OnCardsChanged;
        _vault.StateChanged += OnCardsChanged;
        _connections.Changed += OnCardsChanged;
        _status.PropertyChanged += OnStatusChanged;

        _clock = _dispatcher.CreateTimer();
        _clock.Interval = ClockInterval;
        _clock.Tick += (_, _) => _throttle.Schedule();
        _clock.Start();

        _ = RefreshAsync();
    }

    /// <summary>Hero card: "O Doorman está ativo", "...pausado", "...bloqueado" or "O servidor está parado".</summary>
    [ObservableProperty]
    public partial string HeroTitleText { get; set; } = "";

    /// <summary>Hero card, one line: server address, active connections and connected clients.</summary>
    [ObservableProperty]
    public partial string HeroSubtitleText { get; set; } = "";

    [ObservableProperty]
    public partial string HeroGlyph { get; set; } = "\uE930";

    /// <summary>Tint of the hero icon circle.</summary>
    [ObservableProperty]
    public partial Brush HeroBrush { get; set; } = Formatting.Brush("AccentFillColorDefaultBrush");

    /// <summary>Colour of the glyph inside the hero circle.</summary>
    [ObservableProperty]
    public partial Brush HeroIconBrush { get; set; } = Formatting.Brush("AccentTextFillColorPrimaryBrush");

    /// <summary>True when the server is down while the app is unlocked and not paused: shows "Reiniciar servidor".</summary>
    [ObservableProperty]
    public partial bool ShowRestart { get; set; }

    [ObservableProperty]
    public partial string PendingBannerText { get; set; } = "";

    public ObservableCollection<ActiveConnectionItemViewModel> ActiveConnections { get; } = [];

    [ObservableProperty]
    public partial bool HasActiveConnections { get; set; }

    /// <summary>Value of the top gridline of the chart.</summary>
    [ObservableProperty]
    public partial string ChartMaxText { get; set; } = "1";

    /// <summary>Value of the middle gridline; empty when the maximum is too small to halve.</summary>
    [ObservableProperty]
    public partial string ChartHalfText { get; set; } = "";

    [ObservableProperty]
    public partial string VaultStateText { get; set; } = "";

    [ObservableProperty]
    public partial string VaultDetailText { get; set; } = "";

    [ObservableProperty]
    public partial string ServerStateText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsServerRunning { get; set; }

    [ObservableProperty]
    public partial string ServerAddress { get; set; } = "";

    [ObservableProperty]
    public partial string ServerErrorText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasServerError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRestartIdle))]
    public partial bool IsRestarting { get; set; }

    public bool IsRestartIdle => !IsRestarting;

    [ObservableProperty]
    public partial string ClientsCountText { get; set; } = "0";

    [ObservableProperty]
    public partial string ClientsNamesText { get; set; } = "";

    [ObservableProperty]
    public partial string PendingCountText { get; set; } = "0";

    [ObservableProperty]
    public partial string PendingDetailText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasPending { get; set; }

    /// <summary>Caution colour for the pending count while approvals wait; the normal text colour otherwise.</summary>
    [ObservableProperty]
    public partial Brush PendingForeground { get; set; } = Formatting.Brush("TextFillColorPrimaryBrush");

    [ObservableProperty]
    public partial string TotalText { get; set; } = "0";

    [ObservableProperty]
    public partial string ExecutedText { get; set; } = "0";

    [ObservableProperty]
    public partial string BlockedText { get; set; } = "0";

    [ObservableProperty]
    public partial string DeniedText { get; set; } = "0";

    [ObservableProperty]
    public partial string FailedText { get; set; } = "0";

    [ObservableProperty]
    public partial string AverageText { get; set; } = Formatting.Dash;

    public ObservableCollection<HourBarViewModel> Bars { get; } = [];

    public ObservableCollection<HistoryEntryItemViewModel> Recent { get; } = [];

    [ObservableProperty]
    public partial bool HasRecent { get; set; }

    /// <summary>"Mais lentas hoje": the five slowest executed requests since midnight.</summary>
    public ObservableCollection<SlowRequestItemViewModel> Slowest { get; } = [];

    [ObservableProperty]
    public partial bool HasSlowest { get; set; }

    /// <summary>"Bloqueios por cliente": requests blocked since midnight, per client, most first.</summary>
    public ObservableCollection<BlockedClientItemViewModel> BlockedByClient { get; } = [];

    [ObservableProperty]
    public partial bool HasBlockedByClient { get; set; }

    /// <summary>Copies the MCP address to the clipboard.</summary>
    [RelayCommand]
    private void CopyAddress()
    {
        var package = new DataPackage();
        package.SetText(ServerAddress);
        Clipboard.SetContent(package);
    }

    /// <summary>Stops and starts the MCP server (for example after a port change or a busy port).</summary>
    [RelayCommand]
    private async Task RestartServerAsync()
    {
        IsRestarting = true;
        try
        {
            await _server.StopAsync();
            await _server.StartAsync();
        }
        finally
        {
            IsRestarting = false;
            RefreshCards();
        }
    }

    /// <summary>Updates the status cards now and the numbers, chart and recent list in the background.</summary>
    public async Task RefreshAsync()
    {
        RefreshCards();

        var version = ++_version;
        var now = _time.GetUtcNow();
        var startOfToday = new DateTimeOffset(DateTime.Today);
        var since = now - TimeSpan.FromHours(23);
        var snapshot = await Task.Run(() => new Snapshot(
            _history.GetStats(startOfToday, now),
            _history.GetStats(since, now),
            _history.Query(new HistoryFilter { Take = RecentCount }).Items));

        if (version != _version)
        {
            return;
        }

        ApplyNumbers(snapshot.Today);
        ApplyChart(snapshot.Hours);
        ApplyInsights(snapshot.Today);
        if (!Recent.Select(item => item.Id).SequenceEqual(snapshot.Recent.Select(entry => entry.Id)))
        {
            Recent.Clear();
            foreach (var entry in snapshot.Recent)
            {
                Recent.Add(new HistoryEntryItemViewModel(entry));
            }
        }

        HasRecent = Recent.Count > 0;
    }

    public void Dispose()
    {
        _history.Added -= OnHistoryAdded;
        _monitor.Changed -= OnActivityChanged;
        _approvals.PendingChanged -= OnCardsChanged;
        _server.StateChanged -= OnCardsChanged;
        _vault.StateChanged -= OnCardsChanged;
        _connections.Changed -= OnCardsChanged;
        _status.PropertyChanged -= OnStatusChanged;
        _clock.Stop();
        _throttle.Stop();
    }

    private void OnHistoryAdded(object? sender, HistoryEntry entry) => _dispatcher.TryEnqueue(_throttle.Schedule);

    private void OnActivityChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(_throttle.Schedule);

    private void OnCardsChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(RefreshCards);

    private void OnStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppStatusViewModel.Kind) or nameof(AppStatusViewModel.IsPaused))
        {
            _dispatcher.TryEnqueue(RefreshCards);
        }
    }

    private void RefreshCards()
    {
        var settings = _settings.Load();

        VaultStateText = Loc.Enum(_vault.State);
        VaultDetailText = _vault.State == VaultState.NotInitialized
            ? Loc.Get("Dashboard", "VaultDetailNotCreated")
            : _vault.HasMasterPassword
                ? Loc.Get("Dashboard", _vault.UnlocksWithWindows ? "VaultDetailBoth" : "VaultDetailPassword")
                : Loc.Get("Dashboard", "VaultDetailWindows");

        IsServerRunning = _server.IsRunning;
        ServerStateText = Loc.Get("Dashboard", IsServerRunning ? "ServerRunning" : "ServerStopped");
        ServerAddress = $"http://127.0.0.1:{_server.Port ?? settings.Port}/mcp";
        HasServerError = !IsServerRunning && !string.IsNullOrWhiteSpace(_server.LastError);
        ServerErrorText = HasServerError ? _server.LastError! : "";

        var sessions = _monitor.Sessions;
        ClientsCountText = sessions.Count.ToString(Formatting.Culture);
        ClientsNamesText = sessions.Count == 0
            ? Loc.Get("Dashboard", "ClientsNone")
            : string.Join(", ", sessions.Select(session => session.Client.Name).Distinct());

        var pending = _approvals.Pending.Count;
        PendingCountText = pending.ToString(Formatting.Culture);
        HasPending = pending > 0;
        PendingForeground = Formatting.Brush(HasPending ? "DoormanCautionBrush" : "TextFillColorPrimaryBrush");
        PendingDetailText = HasPending ? Loc.Get("Dashboard", "PendingWaiting") : Loc.Get("Dashboard", "PendingNone");
        PendingBannerText = pending == 1
            ? Loc.Get("Dashboard", "PendingBannerOne")
            : Loc.Format("Dashboard", "PendingBannerMany", pending);

        var now = _time.GetUtcNow();
        var active = _connections.GetAll()
            .Where(profile => profile.IsActiveAt(now))
            .Select(profile => new ActiveConnectionItemViewModel(profile, now))
            .ToList();
        var unchanged = ActiveConnections.Select(item => (item.Name, item.UntilText, item.EnvironmentText))
            .SequenceEqual(active.Select(item => (item.Name, item.UntilText, item.EnvironmentText)));
        if (!unchanged)
        {
            ActiveConnections.Clear();
            foreach (var item in active)
            {
                ActiveConnections.Add(item);
            }
        }

        HasActiveConnections = ActiveConnections.Count > 0;
        RefreshHero(sessions.Count);
    }

    private void RefreshHero(int clients)
    {
        var locked = _vault.State != VaultState.Unlocked;
        var paused = _status.IsPaused;
        var stopped = !locked && !paused && !IsServerRunning;

        HeroTitleText = Loc.Get("Dashboard", locked ? "HeroLocked" : paused ? "HeroPaused" : stopped ? "HeroServerStopped" : "HeroActive");
        var (glyph, fill, icon) = locked ? ("\uE72E", "DoormanNeutralBrush", "TextFillColorSecondaryBrush")
            : paused ? ("\uE769", "DoormanCautionBrush", "DoormanCautionBrush")
            : stopped ? ("\uE7BA", "DoormanCriticalBrush", "DoormanCriticalBrush")
            : ("\uE930", "AccentFillColorDefaultBrush", "AccentTextFillColorPrimaryBrush");
        HeroGlyph = glyph;
        HeroBrush = Formatting.Brush(fill);
        HeroIconBrush = Formatting.Brush(icon);
        ShowRestart = stopped;

        var connections = ActiveConnections.Count;
        var parts = new List<string>
        {
            HasServerError ? ServerErrorText : ServerAddress,
            connections switch
            {
                0 => Loc.Get("Dashboard", "HeroConnectionsNone"),
                1 => Loc.Get("Dashboard", "HeroConnectionsOne"),
                _ => Loc.Format("Dashboard", "HeroConnectionsMany", connections),
            },
            clients switch
            {
                0 => Loc.Get("Dashboard", "HeroClientsNone"),
                1 => Loc.Get("Dashboard", "HeroClientsOne"),
                _ => Loc.Format("Dashboard", "HeroClientsMany", clients),
            },
        };
        HeroSubtitleText = string.Join("  ·  ", parts);
    }

    private void ApplyNumbers(HistoryStats stats)
    {
        TotalText = stats.Total.ToString("N0", Formatting.Culture);
        ExecutedText = stats.Executed.ToString("N0", Formatting.Culture);
        BlockedText = stats.Blocked.ToString("N0", Formatting.Culture);
        DeniedText = stats.Denied.ToString("N0", Formatting.Culture);
        FailedText = stats.Failed.ToString("N0", Formatting.Culture);
        AverageText = stats.Executed == 0 ? Formatting.Dash : Formatting.Duration((long)Math.Round(stats.AverageDurationMs));
    }

    private void ApplyInsights(HistoryStats stats)
    {
        if (!Slowest.Select(item => item.Id).SequenceEqual(stats.SlowestToday.Select(entry => entry.Id)))
        {
            Slowest.Clear();
            foreach (var entry in stats.SlowestToday)
            {
                Slowest.Add(new SlowRequestItemViewModel(entry));
            }
        }

        HasSlowest = Slowest.Count > 0;

        var blocked = stats.BlockedByClient.Select(pair => (pair.Key, pair.Value)).ToList();
        if (!BlockedByClient.Select(item => (item.ClientText, item.Count))
                .SequenceEqual(blocked))
        {
            BlockedByClient.Clear();
            foreach (var (client, count) in blocked)
            {
                BlockedByClient.Add(new BlockedClientItemViewModel(client, count));
            }
        }

        HasBlockedByClient = BlockedByClient.Count > 0;
    }

    private void ApplyChart(HistoryStats stats)
    {
        var buckets = stats.PerHour;
        var busiest = buckets.Count == 0 ? 0 : buckets.Max(bucket => bucket.Executed + bucket.NotExecuted);
        // Round axis: the top gridline is twice a "nice" step (1, 2, 3, 4, 5, 6, 8 × 10ⁿ), so both labels are whole numbers.
        var step = NiceStep(Math.Max(1, busiest) / 2.0);
        var largest = step * 2;
        ChartMaxText = largest.ToString("N0", Formatting.Culture);
        ChartHalfText = step.ToString("N0", Formatting.Culture);

        Bars.Clear();
        foreach (var bucket in buckets)
        {
            Bars.Add(new HourBarViewModel(
                bucket.HourStart,
                bucket.Executed,
                bucket.NotExecuted,
                Scale(bucket.Executed, largest),
                Scale(bucket.NotExecuted, largest)));
        }
    }

    /// <summary>Smallest whole number of the form m × 10ⁿ (m in 1, 2, 3, 4, 5, 6, 8) that is at least <paramref name="value"/>.</summary>
    private static int NiceStep(double value)
    {
        int[] multipliers = [1, 2, 3, 4, 5, 6, 8];
        for (var magnitude = 1; ; magnitude *= 10)
        {
            foreach (var multiplier in multipliers)
            {
                if (multiplier * magnitude >= value)
                {
                    return multiplier * magnitude;
                }
            }
        }
    }

    /// <summary>Height for a count: proportional to the top of the axis, and at least 2 DIP so small counts stay visible.</summary>
    private static double Scale(int count, int largest)
    {
        if (count <= 0)
        {
            return 0;
        }

        return Math.Max(2, count * ChartHeight / largest);
    }

    private sealed record Snapshot(HistoryStats Today, HistoryStats Hours, IReadOnlyList<HistoryEntry> Recent);
}
