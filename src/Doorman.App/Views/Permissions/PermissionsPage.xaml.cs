using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Permissões screen: per-connection permissions, saved as they change.</summary>
public sealed partial class PermissionsPage : Page
{
    public PermissionsPage()
    {
        ViewModel = App.Current.Services.Get<PermissionsViewModel>();
        InitializeComponent();
    }

    public PermissionsViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private void CopyFrom_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var others = ViewModel.OtherConnections();
        if (others.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = Loc.Get("Permissions", "NoOtherConnections"),
                IsEnabled = false,
            });
        }

        foreach (var other in others)
        {
            var item = new MenuFlyoutItem { Text = other.Name };
            item.Click += (_, _) => ViewModel.CopyFrom(other);
            menu.Items.Add(item);
        }

        menu.ShowAt((FrameworkElement)sender);
    }

    private async void BlockAll_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("Permissions", "BlockAllTitle"),
            Loc.Get("Permissions", "BlockAllText"),
            Loc.Get("Permissions", "BlockAllConfirm"));
        if (confirmed)
        {
            ViewModel.BlockAll();
        }
    }
}
