using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Doorman.App.Views;

/// <summary>Unlock screen. Logic lives in <see cref="UnlockViewModel"/>.</summary>
public sealed partial class UnlockPage : Page
{
    public UnlockPage()
    {
        ViewModel = App.Current.Services.Get<UnlockViewModel>();
        InitializeComponent();
    }

    public UnlockViewModel ViewModel { get; }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = ((PasswordBox)sender).Password;

    private void PasswordInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.UnlockCommand.CanExecute(null))
        {
            ViewModel.UnlockCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void ForgotPassword_Click(object sender, RoutedEventArgs e)
    {
        EraseConfirmBox.Text = string.Empty;
        EraseDialog.XamlRoot = XamlRoot;
        var result = await EraseDialog.ShowThemedAsync();
        if (result == ContentDialogResult.Primary)
        {
            ViewModel.EraseCommand.Execute(null);
        }
    }

    private void EraseConfirmBox_TextChanged(object sender, TextChangedEventArgs e) =>
        ViewModel.EraseConfirmation = ((TextBox)sender).Text;
}
