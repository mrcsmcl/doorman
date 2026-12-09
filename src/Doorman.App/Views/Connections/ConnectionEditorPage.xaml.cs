using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>
/// Editor for one connection, opened inside the shell frame (Conexões stays selected).
/// The navigation parameter is the connection Id, or null for a new connection.
/// </summary>
public sealed partial class ConnectionEditorPage : Page
{
    public ConnectionEditorPage()
    {
        ViewModel = App.Current.Services.Get<ConnectionEditorViewModel>();
        ViewModel.Saved += (_, _) => GoBack();
        InitializeComponent();
    }

    public ConnectionEditorViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Load(e.Parameter as Guid?);
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = ((PasswordBox)sender).Password;

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void GoBack()
    {
        if (Frame is { CanGoBack: true })
        {
            Frame.GoBack();
        }
    }
}
