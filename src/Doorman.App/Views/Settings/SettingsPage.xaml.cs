using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>
/// Configurações screen. Each control saves at once through <see cref="SettingsViewModel"/>. This code-behind only
/// hosts the dialogs (it owns the XamlRoot) and routes the switches that need a confirmation.
/// </summary>
public sealed partial class SettingsPage : Page, ISettingsPrompts
{
    public SettingsPage()
    {
        ViewModel = App.Current.Services.Get<SettingsViewModel>();
        ViewModel.Prompts = this;
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Assistant.Commit();
        ViewModel.Dispose();
    }

    async Task<bool> ISettingsPrompts.ConfirmAsync(string title, string text, string confirmText) =>
        await ConfirmDialogs.ConfirmAsync(XamlRoot, title, text, confirmText);

    async Task<MasterPasswordChange?> ISettingsPrompts.ChangeMasterPasswordAsync(bool requireCurrent, string title, string confirmText)
    {
        var dialog = new MasterPasswordDialog(title, confirmText, requireCurrent) { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary ? dialog.Result : null;
    }

    async Task<string?> ISettingsPrompts.AskNewBackupPasswordAsync()
    {
        var dialog = new BackupPasswordDialog { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary ? dialog.Password : null;
    }

    async Task<string?> ISettingsPrompts.AskBackupFilePasswordAsync(string error)
    {
        var dialog = new ImportPasswordDialog(error) { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary ? dialog.Password : null;
    }

    async Task<bool> ISettingsPrompts.ConfirmReplaceAsync(int connections, int clients, int savedQueries)
    {
        var dialog = new ReplaceBackupDialog(connections, clients, savedQueries) { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }

    Task<string?> ISettingsPrompts.PickBackupSavePathAsync(string suggestedName) => BackupPickers.SaveFileAsync(suggestedName);

    Task<string?> ISettingsPrompts.PickBackupOpenPathAsync() => BackupPickers.OpenFileAsync();

    Task<string?> ISettingsPrompts.PickFolderAsync() => BackupPickers.FolderAsync();

    private void AssistantField_LostFocus(object sender, RoutedEventArgs e) => ViewModel.Assistant.Commit();

    /// <summary>Offers the known models without typing; any other name is accepted.</summary>
    private void AssistantModel_GotFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Assistant.ModelSuggestions.Count > 0)
        {
            ((AutoSuggestBox)sender).IsSuggestionListOpen = true;
        }
    }

    private void AssistantModel_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        ViewModel.Assistant.Commit();

    private async void AutoBackup_Toggled(object sender, RoutedEventArgs e) =>
        await ViewModel.ChangeAutoBackupEnabledAsync(((ToggleSwitch)sender).IsOn);

    private async void RequireClientToken_Toggled(object sender, RoutedEventArgs e) =>
        await ViewModel.ChangeRequireClientTokenAsync(((ToggleSwitch)sender).IsOn);

    private async void AskForMasterPassword_Toggled(object sender, RoutedEventArgs e) =>
        await ViewModel.ChangeAskForMasterPasswordAsync(((ToggleSwitch)sender).IsOn);
}
