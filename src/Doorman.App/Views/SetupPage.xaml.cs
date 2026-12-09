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
        InitializeComponent();
    }

    public SetupViewModel ViewModel { get; }

    private void ProtectionOption_Checked(object sender, RoutedEventArgs e) =>
        ViewModel.UseMasterPassword = ReferenceEquals(sender, MasterPasswordOption);

    // PasswordBox.Password is not a dependency property, so it is copied into the view model on each change.
    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = ((PasswordBox)sender).Password;

    private void ConfirmInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.PasswordConfirmation = ((PasswordBox)sender).Password;
}
