using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Clientes de IA screen: client cards, plus the create, edit, configuration and token dialogs.</summary>
public sealed partial class ClientsPage : Page
{
    public ClientsPage()
    {
        ViewModel = App.Current.Services.Get<ClientsViewModel>();
        ViewModel.EditRequested += (_, item) => _ = EditAsync(item);
        ViewModel.ShowConfigRequested += (_, item) => _ = ShowConfigAsync(item);
        ViewModel.RegenerateRequested += (_, item) => _ = RegenerateAsync(item);
        ViewModel.ConfigureRequested += (_, item) => _ = ConfigureAsync(item);
        ViewModel.ConfigureRequested += (_, item) => _ = ConfigureAsync(item);
        ViewModel.DeleteRequested += (_, item) => _ = DeleteAsync(item);
        InitializeComponent();
    }

    public ClientsViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private async void NewClient_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ClientEditorDialog(
            Loc.Get("Clients", "NewClientTitle"),
            Loc.Get("Clients", "CreateButton"),
            "",
            AiClientKind.ClaudeCode,
            ViewModel.ConnectionOptions(),
            Array.Empty<Guid>())
        {
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.Result is not { } result)
        {
            return;
        }

        var (client, token) = ViewModel.Create(result.Name, result.Kind, result.ConnectionIds, result.ReadOnly);
        await ShowTokenAsync(Loc.Get("Clients", "TokenTitle"), client.Id, client.Kind, token.Token);
    }

    private async Task EditAsync(ClientItemViewModel item)
    {
        var dialog = new ClientEditorDialog(
            Loc.Get("Clients", "EditClientTitle"),
            Loc.Get("Clients", "SaveButton"),
            item.Name,
            item.Kind,
            ViewModel.ConnectionOptions(),
            ViewModel.SelectedConnectionIds(item.Id),
            item.ReadOnly)
        {
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowThemedAsync() == ContentDialogResult.Primary && dialog.Result is { } result)
        {
            ViewModel.Update(item.Id, result.Name, result.Kind, result.ConnectionIds, result.ReadOnly);
        }
    }

    private async Task ShowConfigAsync(ClientItemViewModel item)
    {
        var dialog = new ClientTokenDialog(
            Loc.Format("Clients", "ConfigTitle", item.Name),
            item.Kind,
            ViewModel.Port,
            null)
        {
            XamlRoot = XamlRoot,
        };
        await dialog.ShowThemedAsync();
    }

    private async Task RegenerateAsync(ClientItemViewModel item)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("Clients", "RegenerateTitle"),
            Loc.Get("Clients", "RegenerateText"),
            Loc.Get("Clients", "RegenerateConfirm"));
        if (!confirmed)
        {
            return;
        }

        var token = ViewModel.Regenerate(item);
        await ShowTokenAsync(Loc.Get("Clients", "TokenTitle"), item.Id, item.Kind, token.Token);
    }

    /// <summary>The token is only known when it is made, so configuring from the menu makes a new one.</summary>
    private async Task ConfigureAsync(ClientItemViewModel item)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("Clients", "ConfigureTitle"),
            Loc.Get("Clients", "ConfigureText"),
            Loc.Get("Clients", "ConfigureConfirm"));
        if (!confirmed)
        {
            return;
        }

        var token = ViewModel.Regenerate(item);
        await ShowTokenAsync(Loc.Get("Clients", "TokenTitle"), item.Id, item.Kind, token.Token);
    }

    private async Task DeleteAsync(ClientItemViewModel item)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("Clients", "DeleteTitle"),
            Loc.Format("Clients", "DeleteText", item.Name),
            Loc.Get("Clients", "DeleteConfirm"));
        if (confirmed)
        {
            ViewModel.Delete(item);
        }
    }

    private async Task ShowTokenAsync(string title, Guid clientId, AiClientKind kind, string token)
    {
        var configure = ViewModel.BeginConfigure(clientId, kind, token);
        var dialog = new ClientTokenDialog(title, kind, ViewModel.Port, token, configure) { XamlRoot = XamlRoot };
        await dialog.ShowThemedAsync();
    }

    private void ActiveSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: ClientItemViewModel item } toggle)
        {
            ViewModel.SetEnabled(item, toggle.IsOn);
        }
    }
}
