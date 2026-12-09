using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// Asks for a new master password (twice, with a strength hint) and, when one exists, the current password.
/// PasswordBox values are copied into the view model on each change, because PasswordBox.Password is not a dependency property.
/// </summary>
public sealed partial class MasterPasswordDialog : ContentDialog
{
    public MasterPasswordDialog(string title, string confirmText, bool requireCurrent)
    {
        ViewModel = new MasterPasswordDialogViewModel(requireCurrent);
        InitializeComponent();
        Title = title;
        PrimaryButtonText = confirmText;
        CloseButtonText = Loc.Get("Connections", "CancelButton");
    }

    public MasterPasswordDialogViewModel ViewModel { get; }

    /// <summary>The typed passwords, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public MasterPasswordChange? Result => ViewModel.CanConfirm ? ViewModel.ToChange() : null;

    private void CurrentInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Current = ((PasswordBox)sender).Password;

    private void NewInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.New = ((PasswordBox)sender).Password;

    private void ConfirmInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Confirmation = ((PasswordBox)sender).Password;
}
