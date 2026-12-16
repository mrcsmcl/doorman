using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Consultas salvas screen: the saved-query cards, plus the create, edit and delete dialogs.</summary>
public sealed partial class SavedQueriesPage : Page
{
    public SavedQueriesPage()
    {
        ViewModel = App.Current.Services.Get<SavedQueriesViewModel>();
        ViewModel.EditRequested += (_, item) => _ = EditAsync(item);
        ViewModel.DeleteRequested += (_, item) => _ = DeleteAsync(item);
        ViewModel.OpenInConsoleRequested += (_, item) => OpenInConsole(item);
        InitializeComponent();
    }

    public SavedQueriesViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private async void NewQuery_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SavedQueryEditorDialog(
            Loc.Get("SavedQueries", "NewQueryTitle"),
            Loc.Get("SavedQueries", "CreateButton"),
            ViewModel.Connections(),
            null,
            ViewModel.NamesExcept(null))
        {
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowThemedAsync() == ContentDialogResult.Primary && dialog.Result is { } result)
        {
            ViewModel.Save(null, result);
        }
    }

    private async Task EditAsync(SavedQueryItemViewModel item)
    {
        var existing = ViewModel.Find(item.Id);
        if (existing is null)
        {
            return;
        }

        var dialog = new SavedQueryEditorDialog(
            Loc.Get("SavedQueries", "EditQueryTitle"),
            Loc.Get("SavedQueries", "SaveButton"),
            ViewModel.Connections(),
            existing,
            ViewModel.NamesExcept(item.Id))
        {
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowThemedAsync() == ContentDialogResult.Primary && dialog.Result is { } result)
        {
            ViewModel.Save(item.Id, result);
        }
    }

    /// <summary>"Abrir no Console": a new Console tab with the query's SQL and connection.</summary>
    private void OpenInConsole(SavedQueryItemViewModel item)
    {
        if (ViewModel.Find(item.Id) is not { } query)
        {
            return;
        }

        App.Current.Services.Get<ConsoleWorkspace>().RequestOpen(new ConsoleOpenRequest(query.Name, query.Sql, query.ConnectionId));
        ShellPage.Current?.NavigateTo("Console");
    }

    private async Task DeleteAsync(SavedQueryItemViewModel item)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("SavedQueries", "DeleteTitle"),
            Loc.Format("SavedQueries", "DeleteText", item.Name),
            Loc.Get("SavedQueries", "DeleteConfirm"));
        if (confirmed)
        {
            ViewModel.Delete(item);
        }
    }
}
