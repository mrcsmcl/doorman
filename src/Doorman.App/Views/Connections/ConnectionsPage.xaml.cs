using System.Security.Cryptography;
using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Doorman.App.Views;

/// <summary>
/// Conexões screen: one card per connection, search and filters, plus the entry points to the editor, the export and
/// import dialogs (".doorman", JSON, tnsnames.ora), the re-authentication of "Copiar senha" and the delete
/// confirmations (one card or the selected ones).
/// </summary>
public sealed partial class ConnectionsPage : Page
{
    public ConnectionsPage()
    {
        ViewModel = App.Current.Services.Get<ConnectionsViewModel>();
        ViewModel.EditRequested += (_, item) => Frame.Navigate(typeof(ConnectionEditorPage), item.Id);
        ViewModel.DeleteRequested += OnDeleteRequested;
        ViewModel.ExportSelectedRequested += OnExportSelectedRequested;
        ViewModel.ExportSelectedJsonRequested += OnExportSelectedJsonRequested;
        ViewModel.CopyPasswordRequested += OnCopyPasswordRequested;
        ViewModel.DeleteSelectedRequested += OnDeleteSelectedRequested;
        InitializeComponent();
    }

    public ConnectionsViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private void NewConnection_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(ConnectionEditorPage), null);

    private async void Export_Click(object sender, RoutedEventArgs e) => await ExportAsync(preselected: null);

    /// <summary>Bulk "Exportar": the same dialog, with only the selected connections ticked.</summary>
    private async void OnExportSelectedRequested(object? sender, IReadOnlyList<Guid> connectionIds) =>
        await ExportAsync(connectionIds);

    private async Task ExportAsync(IReadOnlyCollection<Guid>? preselected)
    {
        var export = App.Current.Services.Get<ConnectionExportViewModel>();
        if (preselected is not null)
        {
            export.Preselect(preselected);
        }

        var dialog = new ExportConnectionsDialog(export) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.Result is not { } request)
        {
            return;
        }

        var picker = new FileSavePicker { SuggestedFileName = $"conexoes-doorman-{DateTime.Now:yyyyMMdd}" };
        picker.FileTypeChoices.Add(Loc.Get("Connections", "FileTypeName"), new List<string> { ".doorman" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            var count = await export.SaveAsync(request, file.Path);
            ViewModel.ShowResult(InfoBarSeverity.Success, count == 1
                ? Loc.Get("Connections", "ExportDoneOne")
                : Loc.Format("Connections", "ExportDone", count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ViewModel.ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "ExportFailed"), ex.Message);
        }
    }

    private async void ExportJson_Click(object sender, RoutedEventArgs e) => await ExportJsonAsync(preselected: null);

    /// <summary>Bulk "Exportar" → JSON: the same dialog, with only the selected connections ticked.</summary>
    private async void OnExportSelectedJsonRequested(object? sender, IReadOnlyList<Guid> connectionIds) =>
        await ExportJsonAsync(connectionIds);

    /// <summary>
    /// "Exportar JSON": the dialog (which re-authenticates when passwords are included), then where to save. The file
    /// is plain text: with passwords, the result says so.
    /// </summary>
    private async Task ExportJsonAsync(IReadOnlyCollection<Guid>? preselected)
    {
        var export = App.Current.Services.Get<JsonExportViewModel>();
        if (preselected is not null)
        {
            export.Preselect(preselected);
        }

        var dialog = new ExportJsonDialog(export) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.Result is not { } request)
        {
            return;
        }

        var picker = new FileSavePicker { SuggestedFileName = $"conexoes-doorman-{DateTime.Now:yyyyMMdd}" };
        picker.FileTypeChoices.Add(Loc.Get("Connections", "JsonFileTypeName"), new List<string> { ".json" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            var count = await export.SaveAsync(request, file.Path);
            ViewModel.ShowResult(
                InfoBarSeverity.Success,
                count == 1 ? Loc.Get("Connections", "ExportDoneOne") : Loc.Format("Connections", "ExportDone", count),
                request.IncludePasswords ? Loc.Get("Connections", "JsonExportPlainDetail") : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException)
        {
            ViewModel.ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "ExportFailed"), ex.Message);
        }
    }

    private async void ImportDoorman_Click(object sender, RoutedEventArgs e) => await ImportDoormanFileAsync();

    private async void ImportTns_Click(object sender, RoutedEventArgs e) => await ImportFromTnsAsync();

    private async void ImportJson_Click(object sender, RoutedEventArgs e) => await ImportJsonFileAsync();

    private async Task ImportFromTnsAsync()
    {
        var import = App.Current.Services.Get<TnsImportViewModel>();
        var read = await Task.Run(import.Read);
        import.Prepare(read);
        var dialog = new ImportTnsDialog(import) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var result = import.Commit();
        if (result.Failed > 0)
        {
            ViewModel.ShowResult(InfoBarSeverity.Warning, Loc.Format("Connections", "ImportPartial", result.Created, result.Failed));
        }
        else if (result.Created > 0)
        {
            ViewModel.ShowResult(
                InfoBarSeverity.Success,
                result.Created == 1 ? Loc.Get("Connections", "ImportOne") : Loc.Format("Connections", "ImportMany", result.Created),
                Loc.Get("Connections", "TnsImportDone"));
        }
        else
        {
            ViewModel.ShowResult(InfoBarSeverity.Informational, Loc.Get("Connections", "ImportNothing"));
        }
    }

    private async Task ImportDoormanFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".doorman");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        var import = App.Current.Services.Get<ConnectionImportViewModel>();
        ConnectionPackage? package;
        try
        {
            var content = await File.ReadAllTextAsync(file.Path);
            package = await ReadPackageAsync(import, content);
        }
        catch (InvalidDataException ex)
        {
            await ShowInvalidFileAsync(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "ImportFailed"), ex.Message);
            return;
        }

        if (package is null)
        {
            return;
        }

        import.Prepare(package);
        var dialog = new ImportConnectionsDialog(import) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        ShowImportResult(import.Commit());
    }

    /// <summary>
    /// "Importar" → JSON: the same preview as a ".doorman" file. Passwords in the file are encrypted on import; the
    /// connections' saved queries come along without approval; clients and settings in the file are ignored.
    /// </summary>
    private async Task ImportJsonFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        var import = App.Current.Services.Get<ConnectionImportViewModel>();
        FullBackup data;
        try
        {
            var content = await File.ReadAllTextAsync(file.Path);
            data = await Task.Run(() => import.ReadJson(content));
        }
        catch (InvalidDataException ex)
        {
            await ShowInvalidFileAsync(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "ImportFailed"), ex.Message);
            return;
        }

        import.Prepare(data);
        var dialog = new ImportConnectionsDialog(import) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        ShowImportResult(import.Commit());
    }

    /// <summary>Parses the file, asking for its password again after each wrong one. Null when the person cancels.</summary>
    private async Task<ConnectionPackage?> ReadPackageAsync(ConnectionImportViewModel import, string content)
    {
        var needsPassword = import.RequiresPassword(content);
        var error = "";
        while (true)
        {
            string? filePassword = null;
            if (needsPassword)
            {
                var prompt = new ImportPasswordDialog(error) { XamlRoot = XamlRoot };
                if (await prompt.ShowThemedAsync() != ContentDialogResult.Primary)
                {
                    return null;
                }

                filePassword = prompt.Password;
            }

            try
            {
                // PBKDF2 takes about half a second: keep it off the UI thread.
                return await Task.Run(() => import.Read(content, filePassword));
            }
            catch (PackagePasswordException) when (needsPassword)
            {
                error = Loc.Get("Connections", "FilePasswordWrong");
            }
        }
    }

    private void ShowImportResult(ConnectionImportResult result)
    {
        var total = result.Created + result.Replaced;
        var queries = result.Queries switch
        {
            0 => "",
            1 => Loc.Get("Connections", "ImportQueriesDoneOne"),
            _ => Loc.Format("Connections", "ImportQueriesDone", result.Queries),
        };
        if (result.Failed > 0)
        {
            ViewModel.ShowResult(InfoBarSeverity.Warning, Loc.Format("Connections", "ImportPartial", total, result.Failed), queries);
        }
        else if (total == 1)
        {
            ViewModel.ShowResult(InfoBarSeverity.Success, Loc.Get("Connections", "ImportOne"), queries);
        }
        else if (total > 1)
        {
            ViewModel.ShowResult(InfoBarSeverity.Success, Loc.Format("Connections", "ImportMany", total), queries);
        }
        else
        {
            ViewModel.ShowResult(InfoBarSeverity.Informational, Loc.Get("Connections", "ImportNothing"));
        }
    }

    /// <summary>Not a Doorman connections file (or made by a newer version): Portuguese text first, the technical text below.</summary>
    private async Task ShowInvalidFileAsync(string technicalText)
    {
        var dialog = new ContentDialog
        {
            Style = DialogExtensions.DialogStyle,
            XamlRoot = XamlRoot,
            Title = Loc.Get("Connections", "InvalidFileTitle"),
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Get("Connections", "InvalidFileText"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = technicalText,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12,
                        Foreground = Formatting.Brush("TextFillColorSecondaryBrush"),
                        IsTextSelectionEnabled = true,
                    },
                },
            },
            CloseButtonText = Loc.Get("Connections", "OkButton"),
        };
        await dialog.ShowThemedAsync();
    }


    private void ActiveSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: ConnectionItemViewModel item } toggle)
        {
            ViewModel.SetActive(item, toggle.IsOn);
        }
    }

    /// <summary>
    /// "Copiar senha" and "Copiar senha de gravação": the master password again (checked in the dialog) or, without one,
    /// a simple confirmation. Only then is the password decrypted and copied.
    /// </summary>
    private async void OnCopyPasswordRequested(object? sender, CopyPasswordRequest request)
    {
        var item = request.Item;
        var title = Loc.Get("Connections", request.WriteUser ? "CopyWritePasswordTitle" : "CopyPasswordTitle");
        var text = Loc.Format(
            "Connections",
            request.WriteUser ? "CopyWritePasswordText" : "CopyPasswordText",
            item.Name,
            (int)PasswordClipboard.ClearAfter.TotalSeconds);
        var guard = App.Current.Services.Get<PlaintextAccessGuard>();
        PlaintextGrant? grant;
        if (guard.RequiresMasterPassword)
        {
            var dialog = new CopyPasswordDialog(guard, title, text) { XamlRoot = XamlRoot };
            if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            grant = dialog.Grant;
        }
        else
        {
            var confirmed = await ConfirmDialogs.ConfirmAsync(
                XamlRoot, title, text, Loc.Get("Connections", "CopyPasswordAction"));
            grant = guard.WithConfirmation(confirmed);
        }

        if (grant is not null)
        {
            await ViewModel.CopyPasswordAsync(item, request.WriteUser, grant);
        }
    }

    private async void OnDeleteRequested(object? sender, ConnectionItemViewModel item)
    {
        var confirmed = await ConfirmDialogs.ConfirmAsync(
            XamlRoot,
            Loc.Get("Connections", "DeleteTitle"),
            Loc.Format("Connections", "DeleteText", item.Name),
            Loc.Get("Connections", "DeleteConfirm"));
        if (confirmed)
        {
            ViewModel.Delete(item);
        }
    }

    // ===== Selection mode =====

    private void Select_Click(object sender, RoutedEventArgs e) =>
        DispatcherQueue.TryEnqueue(() => SelectAllBox.Focus(FocusState.Programmatic));

    private void CancelSelection_Click(object sender, RoutedEventArgs e) => LeaveSelectionMode();

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // An open menu or dialog takes Esc first.
        if (!ViewModel.IsSelectionMode || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0)
        {
            return;
        }

        args.Handled = true;
        LeaveSelectionMode();
    }

    private void LeaveSelectionMode()
    {
        ViewModel.CancelSelectionCommand.Execute(null);
        DispatcherQueue.TryEnqueue(() => SelectButton.Focus(FocusState.Programmatic));
    }

    /// <summary>Bulk "Excluir": one confirmation with every name, then each card goes the same way as a single delete.</summary>
    private async void OnDeleteSelectedRequested(object? sender, IReadOnlyList<ConnectionItemViewModel> items)
    {
        if (items.Count == 0 || !await ConfirmDeleteSelectedAsync(items))
        {
            return;
        }

        foreach (var item in items)
        {
            ViewModel.Delete(item);
        }

        LeaveSelectionMode();
    }

    /// <summary>The names to be deleted, Produção ones in bold with their badge.</summary>
    private async Task<bool> ConfirmDeleteSelectedAsync(IReadOnlyList<ConnectionItemViewModel> items)
    {
        var names = new StackPanel { Spacing = 6 };
        foreach (var item in items)
        {
            var production = item.Profile.Environment == EnvironmentKind.Production;
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock
            {
                Text = item.Name,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = production ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            });
            if (production)
            {
                line.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["StatusBadgeBorderStyle"],
                    Background = UiBindings.EnvironmentBackground(EnvironmentKind.Production),
                    Child = new TextBlock
                    {
                        Text = Loc.Enum(EnvironmentKind.Production),
                        Foreground = UiBindings.EnvironmentForeground(EnvironmentKind.Production),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    },
                });
            }

            names.Children.Add(line);
        }

        var dialog = new ContentDialog
        {
            Style = DialogExtensions.DialogStyle,
            XamlRoot = XamlRoot,
            Title = items.Count == 1
                ? Loc.Get("Connections", "DeleteTitle")
                : Loc.Format("Connections", "DeleteManyTitle", items.Count),
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Get("Connections", items.Count == 1 ? "DeleteOneText" : "DeleteManyText"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new ScrollViewer { MaxHeight = 280, Content = names },
                },
            },
            PrimaryButtonText = Loc.Get("Connections", "DeleteConfirm"),
            CloseButtonText = Loc.Get("Connections", "CancelButton"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }
}
