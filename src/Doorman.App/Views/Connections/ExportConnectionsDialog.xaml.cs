using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>"Exportar conexões": pick the connections and, optionally, a file password. The file itself is chosen afterwards by the page.</summary>
public sealed partial class ExportConnectionsDialog : ContentDialog
{
    public ExportConnectionsDialog(ConnectionExportViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Title = Loc.Get("Connections", "ExportTitle");
        PrimaryButtonText = Loc.Get("Connections", "ExportAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
    }

    public ConnectionExportViewModel ViewModel { get; }

    /// <summary>The choice after <see cref="ContentDialogResult.Primary"/>; null when nothing is valid.</summary>
    public ConnectionExportRequest? Result => ViewModel.CanExport ? ViewModel.CreateRequest() : null;

    // PasswordBox.Password is not a dependency property, so it is copied into the view model on each change.
    private void FilePassword_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = ((PasswordBox)sender).Password;

    private void FilePasswordConfirm_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.PasswordConfirmation = ((PasswordBox)sender).Password;
}
