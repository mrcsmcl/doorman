using Doorman.App.ViewModels;
using Doorman.App.Services;
using Doorman.Gateway;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Doorman.App.Views;

/// <summary>Main screen after unlocking: navigation pane, header row and the content frame.</summary>
public sealed partial class ShellPage : Page
{
    /// <summary>Navigation tag to page. Tags are also the suffix of the PageTitle* resources in Shell.resw.</summary>
    private static readonly IReadOnlyDictionary<string, Type> Pages = new Dictionary<string, Type>
    {
        ["Dashboard"] = typeof(DashboardPage),
        ["Connections"] = typeof(ConnectionsPage),
        ["Permissions"] = typeof(PermissionsPage),
        ["Clients"] = typeof(ClientsPage),
        ["Activity"] = typeof(ActivityPage),
        ["SavedQueries"] = typeof(SavedQueriesPage),
        ["Console"] = typeof(ConsolePage),
        ["History"] = typeof(HistoryPage),
        ["Settings"] = typeof(SettingsPage),
    };

    private bool _started;

    public ShellPage()
    {
        ViewModel = App.Current.Services.Get<ShellViewModel>();
        InitializeComponent();
        Current = this;
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            ViewModel.Dispose();
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }
        };
    }

    /// <summary>The shell that is on screen (null while the vault is locked or being set up). Lets a page open another screen.</summary>
    public static ShellPage? Current { get; private set; }

    public ShellViewModel ViewModel { get; }

    /// <summary>Opens the screen with this navigation tag, the same as clicking its menu item.</summary>
    public void NavigateTo(string tag)
    {
        if (Pages.ContainsKey(tag))
        {
            Navigate(tag);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;

        // The start page is requested once (first run opens Connections); later unlocks open the Dashboard.
        var requested = App.Current.StartPage;
        App.Current.StartPage = null;
        Navigate(requested is not null && Pages.ContainsKey(requested) ? requested : "Dashboard");
    }

    private void UpdateBar_CloseButtonClick(InfoBar sender, object args) => ViewModel.DismissUpdate();

    private void BackupFailureBar_CloseButtonClick(InfoBar sender, object args) => ViewModel.DismissBackupFailure();

    private async void UpdateAction_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.OfferedRelease is not { } release)
        {
            return;
        }

        // Installing closes the app: a transaction open in the Console is resolved before, while staying is still possible.
        if (!await App.Current.Services.Get<ConsoleService>().LeaveAsync(ConsoleTransactionCause.AppClose))
        {
            return;
        }

        var dialog = new UpdateDialog(new UpdateDialogViewModel(App.Current.Services.Get<UpdateService>(), release), XamlRoot);
        await dialog.ShowThemedAsync();
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        var actions = e.Content is Page page ? PageHeader.GetActions(page) : null;
        PageActionsHost.Content = actions;
        PageActions.Visibility = ViewHelpers.ToVisibility(actions is not null);
    }

    /// <summary>Below this the title, the page buttons and the two global buttons do not fit in one row.</summary>
    private const double OneRowHeaderWidth = 860;

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var oneRow = e.NewSize.Width >= OneRowHeaderWidth;
        Grid.SetRow(PageActions, oneRow ? 0 : 1);
        Grid.SetColumn(PageActions, oneRow ? 1 : 0);
        Grid.SetColumnSpan(PageActions, oneRow ? 1 : 4);
        PageActions.Margin = new Thickness(0, oneRow ? 0 : 12, 0, 0);
        ShowActionsDivider();
    }

    private void PageActionsHost_SizeChanged(object sender, SizeChangedEventArgs e) => ShowActionsDivider();

    /// <summary>Between the page's buttons and the global ones: only in one row, and not while the page hides its buttons.</summary>
    private void ShowActionsDivider() =>
        PageActionsDivider.Visibility = ViewHelpers.ToVisibility(Grid.GetRow(PageActions) == 0 && PageActionsHost.ActualWidth > 0);

    private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is { Tag: string tag })
        {
            Navigate(tag);
        }
    }

    private void Navigate(string tag)
    {
        if (ContentFrame.Content is ConsolePage { ViewModel.HasTransaction: true } console && Pages[tag] != typeof(ConsolePage))
        {
            _ = LeaveConsoleAsync(console, tag);
            return;
        }

        Open(tag);
    }

    /// <summary>The Console has a transaction open: the owner resolves it before another screen opens, or stays.</summary>
    private async Task LeaveConsoleAsync(ConsolePage console, string tag)
    {
        var left = await console.ViewModel.LeaveAsync(ConsoleTransactionCause.PageClose);
        if (!ReferenceEquals(ContentFrame.Content, console))
        {
            return;
        }

        if (left)
        {
            Open(tag);
        }
        else
        {
            SelectMenuItem("Console");
        }
    }

    private void Open(string tag)
    {
        var pageType = Pages[tag];
        if (ContentFrame.SourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType);
        }

        ViewModel.ShowPage(tag);
        SelectMenuItem(tag);
    }

    private void SelectMenuItem(string tag)
    {
        var item = Nav.MenuItems.Concat(Nav.FooterMenuItems)
            .OfType<NavigationViewItem>()
            .FirstOrDefault(i => i.Tag as string == tag);
        if (item is not null)
        {
            Nav.SelectedItem = item;
        }
    }
}
