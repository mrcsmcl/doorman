using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>
/// Console (phase 4.0): connection picker, production banner and the WebView2 with the local page. The browser is set up by
/// <see cref="ConsoleWebView"/>; messages go both ways through the view model, which validates them.
/// </summary>
public sealed partial class ConsolePage : Page
{
    private bool _closed;

    public ConsolePage()
    {
        ViewModel = App.Current.Services.Get<ConsoleViewModel>();
        ViewModel.MessageForPage += OnMessageForPage;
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

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        ViewModel.SetTheme(ActualTheme == ElementTheme.Dark);
        if (!ViewModel.ShowsBrowser)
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
