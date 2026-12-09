using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Painel: status hero, today's numbers, the last 24 hours and the latest requests.</summary>
public sealed partial class DashboardPage : Page
{
    public DashboardPage()
    {
        ViewModel = App.Current.Services.Get<DashboardViewModel>();
        InitializeComponent();
        ViewModel.Bars.CollectionChanged += (_, _) => UpdateBarWidth();
    }

    public DashboardViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private void SeePending_Click(object sender, RoutedEventArgs e) =>
        ShellPage.Current?.NavigateTo("Activity");

    private void SeeConnections_Click(object sender, RoutedEventArgs e) =>
        ShellPage.Current?.NavigateTo("Connections");

    private void ActiveConnections_ItemClick(object sender, ItemClickEventArgs e) =>
        ShellPage.Current?.NavigateTo("Connections");

    private void Kpi_Click(object sender, RoutedEventArgs e) =>
        ShellPage.Current?.NavigateTo("History");

    private void SeeHistory_Click(object sender, RoutedEventArgs e) =>
        ShellPage.Current?.NavigateTo("History");

    private void BarsControl_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateBarWidth();

    /// <summary>The 24 hours share the chart width equally, so each bar slot is the width divided by the number of hours.</summary>
    private void UpdateBarWidth()
    {
        if (BarsControl.ItemsPanelRoot is ItemsWrapGrid panel && ViewModel.Bars.Count > 0 && BarsControl.ActualWidth > 0)
        {
            panel.ItemWidth = BarsControl.ActualWidth / ViewModel.Bars.Count;
        }
    }
}
