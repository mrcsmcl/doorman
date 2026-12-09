using Doorman.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>Asks for the password of a shared file. Shown again with <paramref name="errorText"/> when the last one was wrong.</summary>
public sealed partial class ImportPasswordDialog : ContentDialog
{
    public ImportPasswordDialog(string errorText)
    {
        ErrorText = errorText;
        HasError = errorText.Length > 0;
        InitializeComponent();
        Title = Loc.Get("Connections", "ImportPasswordTitle");
        PrimaryButtonText = Loc.Get("Connections", "ImportPasswordAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        IsPrimaryButtonEnabled = false;
    }

    /// <summary>Message from the last attempt, empty on the first one.</summary>
    public string ErrorText { get; }

    public bool HasError { get; }

    /// <summary>The typed file password, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public string Password { get; private set; } = "";

    // PasswordBox.Password is not a dependency property, so it is read on each change.
    private void FilePassword_PasswordChanged(object sender, RoutedEventArgs e)
    {
        Password = ((Microsoft.UI.Xaml.Controls.PasswordBox)sender).Password;
        IsPrimaryButtonEnabled = Password.Length > 0;
    }
}
