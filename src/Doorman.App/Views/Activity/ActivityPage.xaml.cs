using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Em uso: pending approvals, running queries and connected clients. Timers stop when the screen is left.</summary>
public sealed partial class ActivityPage : Page
{
    public ActivityPage()
    {
        ViewModel = App.Current.Services.Get<ActivityViewModel>();
        InitializeComponent();
    }

    public ActivityViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }
}
