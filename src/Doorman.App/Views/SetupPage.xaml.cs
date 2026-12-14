using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>First-run wizard. Logic lives in <see cref="SetupViewModel"/>; this code-behind only bridges the PasswordBox controls.</summary>
public sealed partial class SetupPage : Page
{
    public SetupPage()
    {
        ViewModel = App.Current.Services.Get<SetupViewModel>();
        ViewModel.ConfirmReplaceAsync = ConfirmReplaceAsync;
        InitializeComponent();
    }

    public SetupViewModel ViewModel { get; }

    private void ProtectionOption_Checked(object sender, RoutedEventArgs e) =>
        ViewModel.UseMasterPassword = ReferenceEquals(sender, MasterPasswordOption);

    private void OriginOption_Checked(object sender, RoutedEventArgs e) =>
        ViewModel.RestoreFromBackup = ReferenceEquals(sender, RestoreOption);

    private async void ChooseBackup_Click(object sender, RoutedEventArgs e)
    {
        if (await BackupPickers.OpenFileAsync() is { } path)
        {
            ViewModel.BackupPath = path;
        }
    }

    private void BackupFilePassword_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.BackupFilePassword = ((PasswordBox)sender).Password;

    private async Task<bool> ConfirmReplaceAsync(int connections, int clients, int savedQueries)
    {
        var dialog = new ReplaceBackupDialog(connections, clients, savedQueries) { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }

    // PasswordBox.Password is not a dependency property, so it is copied into the view model on each change.
    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = ((PasswordBox)sender).Password;

    private void ConfirmInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.PasswordConfirmation = ((PasswordBox)sender).Password;
}
