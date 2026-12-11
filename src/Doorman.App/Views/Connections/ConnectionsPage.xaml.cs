using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Doorman.App.Views;

/// <summary>Conexões screen: one card per connection, plus the entry points to the editor.</summary>
public sealed partial class ConnectionsPage : Page
{
    public ConnectionsPage()
    {
        ViewModel = App.Current.Services.Get<ConnectionsViewModel>();
        ViewModel.EditRequested += (_, item) => Frame.Navigate(typeof(ConnectionEditorPage), item.Id);
        ViewModel.DeleteRequested += OnDeleteRequested;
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

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var export = App.Current.Services.Get<ConnectionExportViewModel>();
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

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var source = new RadioButtons
        {
            SelectedIndex = 0,
            Items =
            {
                Loc.Get("Connections", "ImportSourceFile"),
                Loc.Get("Connections", "ImportSourceTns"),
            },
        };
        var choose = new ContentDialog
        {
            Title = Loc.Get("Connections", "ImportTitle"),
            Content = source,
            PrimaryButtonText = Loc.Get("Connections", "ImportPasswordAction"),
            CloseButtonText = Loc.Get("Connections", "CancelButton"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await choose.ShowThemedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        if (source.SelectedIndex == 1)
        {
            await ImportFromTnsAsync();
        }
        else
        {
            await ImportDoormanFileAsync();
        }
    }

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
        if (result.Failed > 0)
        {
            ViewModel.ShowResult(InfoBarSeverity.Warning, Loc.Format("Connections", "ImportPartial", total, result.Failed));
        }
        else if (total == 1)
        {
            ViewModel.ShowResult(InfoBarSeverity.Success, Loc.Get("Connections", "ImportOne"));
        }
        else if (total > 1)
        {
            ViewModel.ShowResult(InfoBarSeverity.Success, Loc.Format("Connections", "ImportMany", total));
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
}
