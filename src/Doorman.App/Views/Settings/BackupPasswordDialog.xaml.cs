using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>Asks for the password of a new backup file, twice. The primary button stays off until the two match and are long enough.</summary>
public sealed partial class BackupPasswordDialog : ContentDialog
{
    private string _password = "";
    private string _confirmation = "";

    public BackupPasswordDialog()
    {
        InitializeComponent();
        Title = Loc.Get("Settings", "BackupPasswordTitle");
        PrimaryButtonText = Loc.Get("Settings", "BackupPasswordAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        IsPrimaryButtonEnabled = false;
    }

    /// <summary>The typed password, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public string Password => _password;

    // PasswordBox.Password is not a dependency property, so it is read on each change.
    private void Password_PasswordChanged(object sender, RoutedEventArgs e)
    {
        _password = ((PasswordBox)sender).Password;
        Validate();
    }

    private void Confirmation_PasswordChanged(object sender, RoutedEventArgs e)
    {
        _confirmation = ((PasswordBox)sender).Password;
        Validate();
    }

    private void Validate()
    {
        var error = "";
        if (_password.Length > 0 && _password.Length < SettingsViewModel.MinimumPasswordLength)
        {
            error = Loc.Get("Setup", "PasswordTooShort");
        }
        else if (_confirmation.Length > 0 && _confirmation != _password)
        {
            error = Loc.Get("Setup", "PasswordMismatch");
        }

        ErrorBar.Message = error;
        ErrorBar.IsOpen = error.Length > 0;
        IsPrimaryButtonEnabled = _password.Length >= SettingsViewModel.MinimumPasswordLength && _password == _confirmation;
    }
}
