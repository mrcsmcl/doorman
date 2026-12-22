using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// "Atualização": release notes, then "Atualizar agora" downloads and verifies the MSI inside the dialog and hands over
/// to the installer, after which the app exits. "Cancelar" (or Esc) stops a download in progress.
/// </summary>
public sealed partial class UpdateDialog : ContentDialog
{
    public UpdateDialog(UpdateDialogViewModel viewModel, XamlRoot root)
    {
        ViewModel = viewModel;
        XamlRoot = root;
        InitializeComponent();

        Title = Loc.Get("Updates", "DialogTitle");
        PrimaryButtonText = Loc.Get("Updates", "InstallButton");
        CloseButtonText = Loc.Get("Updates", "CancelButton");
        PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        PrimaryButtonClick += OnPrimaryButtonClick;
        Closing += (_, _) => ViewModel.Cancel();
    }

    public UpdateDialogViewModel ViewModel { get; }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog stays open while the download runs.
        args.Cancel = true;
        if (ViewModel.IsBusy)
        {
            return;
        }

        IsPrimaryButtonEnabled = false;
        var handedOver = await ViewModel.InstallAsync();
        if (handedOver)
        {
            Hide();

            // The installer is already waiting for this process to end.
            await App.Current.ShutdownAsync(canCancel: false);
        }
        else
        {
            IsPrimaryButtonEnabled = true;
        }
    }
}
