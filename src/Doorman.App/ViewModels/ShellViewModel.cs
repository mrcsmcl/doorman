using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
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

    public ShellViewModel(AppStatusViewModel status, UpdateService updates)
    {
        Status = status;
        _updates = updates;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _availableChanged = (_, _) => _dispatcher.TryEnqueue(RefreshUpdate);
        _updates.AvailableChanged += _availableChanged;
        RefreshUpdate();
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

    public void Dispose() => _updates.AvailableChanged -= _availableChanged;

    private void RefreshUpdate()
    {
        OfferedRelease = _updates.Offered;
        UpdateBarText = OfferedRelease is null ? "" : Loc.Format("Shell", "UpdateAvailable", UpdateAssets.Format(OfferedRelease.Version));
        IsUpdateBarOpen = OfferedRelease is not null;
    }
}
