using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Storage;
using Doorman.Updates;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the shell (navigation frame, header row, update bar). The pause and lock commands come from <see cref="Status"/>.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly UpdateService _updates;
    private readonly DispatcherQueue _dispatcher;
    private readonly EventHandler _availableChanged;
    private readonly AutoBackupService _autoBackup;
    private readonly EventHandler _backupAttempted;
    private string? _dismissedBackupError;

    public ShellViewModel(AppStatusViewModel status, UpdateService updates, AutoBackupService autoBackup)
    {
        Status = status;
        _updates = updates;
        _autoBackup = autoBackup;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _availableChanged = (_, _) => _dispatcher.TryEnqueue(RefreshUpdate);
        _updates.AvailableChanged += _availableChanged;
        _backupAttempted = (_, _) => _dispatcher.TryEnqueue(RefreshBackupFailure);
        _autoBackup.Attempted += _backupAttempted;
        RefreshUpdate();
        RefreshBackupFailure();
    }

    public AppStatusViewModel Status { get; }

    /// <summary>Title shown in the header row above the content, for the current page.</summary>
    [ObservableProperty]
    public partial string PageTitle { get; set; } = "";

    /// <summary>The update bar is open while a release is offered and was not dismissed.</summary>
    [ObservableProperty]
    public partial bool IsUpdateBarOpen { get; set; }

    [ObservableProperty]
    public partial string UpdateBarText { get; set; } = "";

    /// <summary>The bar for a failed automatic backup: open while the last attempt failed and the person did not close it.</summary>
    [ObservableProperty]
    public partial bool IsBackupFailureOpen { get; set; }

    [ObservableProperty]
    public partial string BackupFailureText { get; set; } = "";

    /// <summary>The release the bar offers (null when closed).</summary>
    public ReleaseInfo? OfferedRelease { get; private set; }

    /// <summary>Called by the shell when it navigates to the page with this tag (Dashboard, Connections...).</summary>
    public void ShowPage(string tag) => PageTitle = Loc.Get("Shell", "PageTitle" + tag);

    /// <summary>The person closed the bar: no more offers of this version until the app restarts.</summary>
    public void DismissUpdate()
    {
        if (OfferedRelease is { } release)
        {
            _updates.Dismiss(release.Version);
        }
    }

    /// <summary>The person closed the failure bar: it stays closed for this error and opens again for a different one.</summary>
    public void DismissBackupFailure() => _dismissedBackupError = _autoBackup.LastError;

    public void Dispose()
    {
        _updates.AvailableChanged -= _availableChanged;
        _autoBackup.Attempted -= _backupAttempted;
    }

    private void RefreshBackupFailure()
    {
        var error = _autoBackup.LastError;
        BackupFailureText = error is null ? "" : Loc.Format("Shell", "AutoBackupFailed", error);
        IsBackupFailureOpen = error is not null && error != _dismissedBackupError;
    }

    private void RefreshUpdate()
    {
        OfferedRelease = _updates.Offered;
        UpdateBarText = OfferedRelease is null ? "" : Loc.Format("Shell", "UpdateAvailable", UpdateAssets.Format(OfferedRelease.Version));
        IsUpdateBarOpen = OfferedRelease is not null;
    }
}
