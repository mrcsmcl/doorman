using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Updates;
using Microsoft.Extensions.Logging;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the "Atualização" dialog: release notes, then download with progress, SHA-256 check and the hand-over to the
/// installer. <see cref="InstallAsync"/> returns true when the install was handed over and the app must exit.
/// </summary>
public sealed partial class UpdateDialogViewModel : ObservableObject
{
    private readonly UpdateService _updates;
    private readonly ReleaseInfo _release;
    private CancellationTokenSource? _cancellation;

    public UpdateDialogViewModel(UpdateService updates, ReleaseInfo release)
    {
        _updates = updates;
        _release = release;
    }

    public string VersionText => Loc.Format("Updates", "VersionLine", UpdateAssets.Format(_release.Version));

    public string NotesText => string.IsNullOrWhiteSpace(_release.Notes) ? Loc.Get("Updates", "NoNotes") : _release.Notes.Trim();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; set; }

    public bool IsIdle => !IsBusy;

    /// <summary>0..100 while the size is known.</summary>
    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; set; } = true;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string ErrorText { get; set; } = "";

    /// <summary>Stops a download in progress (the dialog is closing).</summary>
    public void Cancel() => _cancellation?.Cancel();

    public async Task<bool> InstallAsync()
    {
        ErrorText = "";
        IsBusy = true;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        StatusText = Loc.Get("Updates", "Downloading");
        _cancellation = new CancellationTokenSource();
        var logger = _updates.CreateLogger();
        try
        {
            // Progress<T> built here posts back to the UI thread.
            var progress = new Progress<DownloadProgress>(Report);
            var verified = await Task.Run(
                () => _updates.CreateDownloader().DownloadAsync(_release, progress, _cancellation.Token),
                _cancellation.Token);

            StatusText = Loc.Get("Updates", "Starting");
            _updates.StartInstall(verified);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (UpdateException ex)
        {
            logger.LogWarning("Update {Version} not installed: {Failure}", UpdateAssets.Format(_release.Version), ex.Failure);
            ErrorText = Loc.Get("Updates", "Error" + ex.Failure);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not start the install of {Version}", UpdateAssets.Format(_release.Version));
            ErrorText = Loc.Get("Updates", "ErrorInstall");
            return false;
        }
        finally
        {
            IsBusy = false;
            if (ErrorText.Length > 0)
            {
                StatusText = "";
            }
        }
    }

    private void Report(DownloadProgress progress)
    {
        var received = FormatMegabytes(progress.BytesReceived);
        if (progress.TotalBytes is > 0 and var total)
        {
            IsProgressIndeterminate = false;
            ProgressValue = Math.Min(100, progress.BytesReceived * 100.0 / total);
            StatusText = Loc.Format("Updates", "DownloadingOf", received, FormatMegabytes(total));
        }
        else
        {
            StatusText = Loc.Format("Updates", "DownloadingBytes", received);
        }
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " MB";
}
