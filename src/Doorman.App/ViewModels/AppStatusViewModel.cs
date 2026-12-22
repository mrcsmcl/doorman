using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

public enum AppStatusKind
{
    Locked,
    Paused,
    ApprovalPending,
    ServerStopped,
    Active,
}

/// <summary>
/// Overall situation of the app, shown in the title-bar pill and in the tray icon and tooltip.
/// Created once (see AppServices). Service events may arrive on any thread, so every refresh runs on the UI thread.
/// </summary>
public sealed partial class AppStatusViewModel : ObservableObject, IDisposable
{
    private const int TrayTooltipMaxLength = 127;

    private readonly IVault _vault;
    private readonly VaultLocker _locker;
    private readonly IGatewayControl _control;
    private readonly IApprovalBroker _approvals;
    private readonly IMcpServer _server;
    private readonly DispatcherQueue _dispatcher;

    public AppStatusViewModel(IVault vault, VaultLocker locker, IGatewayControl control, IApprovalBroker approvals, IMcpServer server)
    {
        _vault = vault;
        _locker = locker;
        _control = control;
        _approvals = approvals;
        _server = server;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _vault.StateChanged += OnServiceChanged;
        _control.Changed += OnServiceChanged;
        _approvals.PendingChanged += OnServiceChanged;
        _server.StateChanged += OnServiceChanged;
        Refresh();
    }

    [ObservableProperty]
    public partial AppStatusKind Kind { get; set; }

    /// <summary>Text of the title-bar pill and of the tray tooltip line (already translated).</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    /// <summary>Tooltip of the title-bar pill: the server error when the server is stopped, otherwise empty.</summary>
    [ObservableProperty]
    public partial string StatusTooltip { get; set; } = "";

    /// <summary>Full tray tooltip, "Doorman — status".</summary>
    [ObservableProperty]
    public partial string TrayToolTip { get; set; } = "";

    /// <summary>File name in Assets for the tray icon (green, amber or gray).</summary>
    [ObservableProperty]
    public partial string TrayIconFile { get; set; } = "Tray-Locked.ico";

    /// <summary>Label of the pause/resume button: "Pausar tudo" or "Retomar".</summary>
    [ObservableProperty]
    public partial string PauseText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial int PendingApprovals { get; set; }

    [ObservableProperty]
    public partial bool HasPendingApprovals { get; set; }

    /// <summary>Locking needs a master password and an unlock that is not automatic with Windows.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(LockCommand))]
    public partial bool CanLock { get; set; }

    [RelayCommand]
    private void TogglePause()
    {
        if (_control.IsPaused)
        {
            _control.Resume();
        }
        else
        {
            _control.Pause();
        }
    }

    [RelayCommand(CanExecute = nameof(CanLock))]
    private Task LockAsync() => _locker.LockAsync(automatic: false);

    public void Dispose()
    {
        _vault.StateChanged -= OnServiceChanged;
        _control.Changed -= OnServiceChanged;
        _approvals.PendingChanged -= OnServiceChanged;
        _server.StateChanged -= OnServiceChanged;
    }

    private void OnServiceChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() => Refresh());

    private void Refresh()
    {
        var unlocked = _vault.State == VaultState.Unlocked;
        IsPaused = _control.IsPaused;
        PendingApprovals = _approvals.Pending.Count;
        HasPendingApprovals = PendingApprovals > 0;
        CanLock = unlocked && _vault.HasMasterPassword && !_vault.UnlocksWithWindows;

        Kind = !unlocked ? AppStatusKind.Locked
            : IsPaused ? AppStatusKind.Paused
            : HasPendingApprovals ? AppStatusKind.ApprovalPending
            : !_server.IsRunning ? AppStatusKind.ServerStopped
            : AppStatusKind.Active;

        StatusText = Loc.Get("Shell", Kind switch
        {
            AppStatusKind.Locked when _vault.State == VaultState.NotInitialized => "StatusFirstRun",
            AppStatusKind.Locked => "StatusLocked",
            AppStatusKind.Paused => "StatusPaused",
            AppStatusKind.ApprovalPending => "StatusApprovalPending",
            AppStatusKind.ServerStopped => "StatusServerStopped",
            _ => "StatusActive",
        });

        var serverError = Kind == AppStatusKind.ServerStopped ? _server.LastError : null;
        StatusTooltip = string.IsNullOrWhiteSpace(serverError)
            ? ""
            : Loc.Format("Shell", "ServerErrorDetail", serverError);

        var tooltip = Loc.Format("Shell", "TrayTooltip", StatusText);
        if (StatusTooltip.Length > 0)
        {
            tooltip += " — " + StatusTooltip;
        }

        TrayToolTip = tooltip.Length > TrayTooltipMaxLength ? tooltip[..TrayTooltipMaxLength] : tooltip;
        TrayIconFile = Kind switch
        {
            AppStatusKind.Active => "Tray-Active.ico",
            AppStatusKind.Locked => "Tray-Locked.ico",
            _ => "Tray-Paused.ico",
        };
        PauseText = Loc.Get("Shell", IsPaused ? "ResumeAll" : "PauseAll");
    }
}
