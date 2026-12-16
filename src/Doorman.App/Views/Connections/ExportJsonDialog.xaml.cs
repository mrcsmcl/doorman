using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// "Exportar JSON": pick the connections and the optional parts. With plain-text passwords, "Exportar" checks the
/// master password (or the typed word) first and keeps the dialog open when it is wrong. The file is chosen afterwards.
/// </summary>
public sealed partial class ExportJsonDialog : ContentDialog
{
    public ExportJsonDialog(JsonExportViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Title = Loc.Get("Connections", "JsonExportTitle");
        PrimaryButtonText = Loc.Get("Connections", "ExportAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        ConfirmationInput.Header = Loc.Format("Connections", "JsonConfirmHeader", viewModel.ConfirmationWord);

        // Forget the typed master password once the dialog is gone (not during the click: that would disable the button).
        Closed += (_, _) =>
        {
            MasterPasswordInput.Password = "";
            ViewModel.MasterPassword = "";
        };
    }

    public JsonExportViewModel ViewModel { get; }

    /// <summary>The choice after <see cref="ContentDialogResult.Primary"/>, already authorized.</summary>
    public JsonExportRequest? Result { get; private set; }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (!ViewModel.CanExport || !await ViewModel.AuthorizeAsync())
            {
                args.Cancel = true;
                MasterPasswordInput.Password = "";
                return;
            }

            Result = ViewModel.CreateRequest();
        }
        finally
        {
            deferral.Complete();
        }
    }

    // PasswordBox.Password is not a dependency property, so it is copied into the view model on each change.
    private void MasterPassword_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.MasterPassword = ((PasswordBox)sender).Password;
}
