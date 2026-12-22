using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.Providers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>
/// Console (phases 4.0 to 4.3): connection picker, production banner, toolbar, editor tabs and the WebView2 with the local
/// page (editor and results). The browser is set up by <see cref="ConsoleWebView"/>; messages go both ways through the view
/// model, which validates them. This page shows the Console's dialogs.
/// </summary>
public sealed partial class ConsolePage : Page, IConsoleDialogs
{
    private bool _closed;

    public ConsolePage()
    {
        ViewModel = App.Current.Services.Get<ConsoleViewModel>();
        ViewModel.MessageForPage += OnMessageForPage;
        ViewModel.Dialogs = this;
        InitializeComponent();
        Loaded += OnLoaded;

        // Locking the vault swaps the whole shell: this page then only gets Unloaded, not OnNavigatedFrom.
        Unloaded += (_, _) => Close();
        ActualThemeChanged += (_, _) => ViewModel.SetTheme(ActualTheme == ElementTheme.Dark);
    }

    public ConsoleViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Close();
    }

    /// <summary>Stops listening and closes the browser. Runs once, from whichever comes first.</summary>
    private void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        ViewModel.MessageForPage -= OnMessageForPage;
        ViewModel.Dispose();
        Browser.Close();
    }

    async Task<IReadOnlyDictionary<string, object?>?> IConsoleDialogs.AskParametersAsync(
        IReadOnlyList<string> names, IDictionary<string, ConsoleParameterValue> remembered)
    {
        var dialog = new ConsoleParametersDialog(names, remembered) { XamlRoot = XamlRoot };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary ? dialog.Values : null;
    }

    async Task<UnsavedAnswer> IConsoleDialogs.AskUnsavedAsync(string title)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.Get("Console", "UnsavedTitle"),
            Content = new TextBlock { Text = Loc.Format("Console", "UnsavedText", title), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.Get("Console", "UnsavedSave"),
            SecondaryButtonText = Loc.Get("Console", "UnsavedDiscard"),
            CloseButtonText = Loc.Get("Console", "UnsavedCancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowThemedAsync() switch
        {
            ContentDialogResult.Primary => UnsavedAnswer.Save,
            ContentDialogResult.Secondary => UnsavedAnswer.Discard,
            _ => UnsavedAnswer.Cancel,
        };
    }

    async Task IConsoleDialogs.SaveAsQueryAsync(string sql, Guid connectionId, DatabaseKind kind)
    {
        using var queries = App.Current.Services.Get<SavedQueriesViewModel>();

        // Parameters found in the SQL come declared as text (the dialog lets the owner change them).
        var parameters = SqlParameterScanner.FindPrompted(sql, kind)
            .Where(SavedQueryEditorViewModel.IsValidParameterName)
            .Select(name => new SavedQueryParameter { Name = name, Type = SavedQueryParameterType.Text })
            .ToArray();
        var draft = new SavedQuery { Name = "", ConnectionId = connectionId, Sql = sql, Parameters = parameters };
        var dialog = new SavedQueryEditorDialog(
            Loc.Get("SavedQueries", "NewQueryTitle"),
            Loc.Get("SavedQueries", "CreateButton"),
            queries.Connections(),
            draft,
            queries.NamesExcept(null))
        {
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowThemedAsync() == ContentDialogResult.Primary && dialog.Result is { } result)
        {
            queries.Save(null, result);
        }
    }

    Task IConsoleDialogs.ShowMessageAsync(string title, string text)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Loc.Get("Console", "MessageClose"),
        };
        return dialog.ShowThemedAsync();
    }

    async Task<bool> IConsoleDialogs.ConfirmRevealAsync(string column)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.Format("Console", "RevealTitle", column),
            Content = new TextBlock { Text = Loc.Get("Console", "RevealText"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.Get("Console", "RevealConfirm"),
            CloseButtonText = Loc.Get("Console", "RevealCancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }

    async Task<bool> IConsoleDialogs.ReviewEditsAsync(ConsoleEditBatch batch)
    {
        var panel = new StackPanel { Width = 560, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("Console", "ReviewSummary", batch.Updates, batch.Inserts, batch.Deletes),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["MonospaceBlockStyle"],
            MaxHeight = 320,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = batch.Sql,
                    Style = (Style)Application.Current.Resources["MonospaceTextStyle"],
                    TextWrapping = TextWrapping.NoWrap,
                    IsTextSelectionEnabled = true,
                },
            },
        });
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Get("Console", "ReviewNote"),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.Get("Console", "ReviewTitle"),
            Content = panel,
            PrimaryButtonText = Loc.Get("Console", "ReviewSave"),
            CloseButtonText = Loc.Get("Console", "ReviewCancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }

    private void Tabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Item is ConsoleTabItem tab)
        {
            _ = ViewModel.CloseTabAsync(tab);
        }
    }

    private void RunAll_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        Invoke(args, "run", ViewModel.CanRun);

    private void RunCurrent_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        Invoke(args, "run-current", ViewModel.CanRun);

    private void Save_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        Invoke(args, "save", ViewModel.CanEdit);

    private void New_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.CanEdit)
        {
            ViewModel.NewTabCommand.Execute(null);
        }
    }

    private void Open_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.CanEdit)
        {
            ViewModel.OpenCommand.Execute(null);
        }
    }

    private void Invoke(KeyboardAcceleratorInvokedEventArgs args, string action, bool allowed)
    {
        args.Handled = true;
        if (allowed)
        {
            ViewModel.InvokeCommand.Execute(action);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        ViewModel.SetTheme(ActualTheme == ElementTheme.Dark);
        await ViewModel.InitializeAsync();
        if (!ViewModel.ShowsBrowser || _closed)
        {
            return;
        }

        try
        {
            await ConsoleWebView.InitializeAsync(Browser, text =>
            {
                if (!_closed)
                {
                    ViewModel.HandlePageMessage(text);
                }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleWebView.ForgetFailedEnvironment();
            if (!_closed)
            {
                ViewModel.ReportBrowserFailure();
            }
        }
    }

    private void OnMessageForPage(object? sender, string json)
    {
        if (!_closed)
        {
            ConsoleWebView.Post(Browser, json);
        }
    }
}
