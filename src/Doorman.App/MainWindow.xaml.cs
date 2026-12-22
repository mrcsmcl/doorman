using System.Runtime.InteropServices;
using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;

namespace Doorman.App;

/// <summary>
/// Main window: custom title bar, root frame that shows the setup, unlock or shell page according to the vault state,
/// theme and close-to-tray behaviour. The tray icon is created here too, so it exists even when the window starts hidden.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int DefaultWidth = 1200;
    private const int DefaultHeight = 780;
    private const int MinimumWidth = 900;
    private const int MinimumHeight = 600;

    private readonly IVault _vault;
    private readonly ISettingsStore _settings;
    private readonly ThemeService _theme;
    private readonly DispatcherQueue _dispatcher;
    private readonly double _scale;
    private MenuFlyoutSubItem? _trayConnections;

    public MainWindow()
    {
        var services = App.Current.Services;
        _vault = services.Get<IVault>();
        _settings = services.Get<ISettingsStore>();
        _theme = services.Get<ThemeService>();
        Status = services.Get<AppStatusViewModel>();
        Tray = services.Get<TrayViewModel>();
        _dispatcher = DispatcherQueue;
        _scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;

        InitializeComponent();

        Title = Loc.Get("Shell", "WindowTitle");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        UpdateDoorIcon();
        PlaceWindow();

        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;

        _vault.StateChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            ShowPageForVaultState();
            UpdateDoorIcon();
        });
        _settings.Changed += (_, _) => _dispatcher.TryEnqueue(ApplySettings);
        Status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppStatusViewModel.TrayIconFile))
            {
                UpdateTrayIcon();
            }
        };

        _theme.Attach(RootGrid);
        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        ApplySettings();
        UpdateCaptionButtons();
        UpdateTrayIcon();
        TrayIcon.ForceCreate(false);
        InitializeTrayConnections();
        ShowPageForVaultState();
    }

    /// <summary>Status pill and tray state, shared with the rest of the app.</summary>
    public AppStatusViewModel Status { get; }

    /// <summary>Tray menu commands.</summary>
    public TrayViewModel Tray { get; }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>Shows the page that matches the vault state (setup, unlock or shell); keeps the current page when it already matches.</summary>
    private void ShowPageForVaultState()
    {
        var page = _vault.State switch
        {
            VaultState.NotInitialized => typeof(SetupPage),
            VaultState.Locked => typeof(UnlockPage),
            _ => typeof(ShellPage),
        };

        if (RootFrame.SourcePageType != page)
        {
            RootFrame.Navigate(page);
        }
    }

    /// <summary>The door is open while the vault is unlocked and closed while it is locked (window icon and title bar).</summary>
    private void UpdateDoorIcon()
    {
        var name = _vault.State == VaultState.Unlocked ? "Doorman-Open" : "Doorman";
        var iconFile = Path.Combine(AppContext.BaseDirectory, "Assets", name + ".ico");
        AppWindow.SetIcon(iconFile);
        WindowIdentity.Apply(WindowNative.GetWindowHandle(this), iconFile);
        DoorImage.Source = new BitmapImage(new Uri($"ms-appx:///Assets/{name}.png"));
    }

    private void ApplySettings() => _theme.Apply(_settings.Load().Theme);

    /// <summary>
    /// Minimize/maximize/close follow the theme chosen in Doorman. With the content extended into the title bar,
    /// Windows paints them for the Windows theme instead, which makes them invisible when the two differ.
    /// </summary>
    private void UpdateCaptionButtons()
    {
        var light = RootGrid.ActualTheme == ElementTheme.Light;
        var ink = light ? ColorHelper.FromArgb(0xE4, 0x00, 0x00, 0x00) : ColorHelper.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        var faded = light ? ColorHelper.FromArgb(0x5C, 0x00, 0x00, 0x00) : ColorHelper.FromArgb(0x5D, 0xFF, 0xFF, 0xFF);
        var hover = light ? ColorHelper.FromArgb(0x0F, 0x00, 0x00, 0x00) : ColorHelper.FromArgb(0x0F, 0xFF, 0xFF, 0xFF);
        var pressed = light ? ColorHelper.FromArgb(0x0A, 0x00, 0x00, 0x00) : ColorHelper.FromArgb(0x0A, 0xFF, 0xFF, 0xFF);

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = ink;
        titleBar.ButtonInactiveForegroundColor = faded;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonHoverForegroundColor = ink;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonPressedForegroundColor = ink;
    }

    /// <summary>Finds the "Conexões" submenu and keeps it current: rebuilt whenever the menu opens and when connections change.</summary>
    private void InitializeTrayConnections()
    {
        if (TrayIcon.ContextFlyout is not MenuFlyout flyout)
        {
            return;
        }

        _trayConnections = flyout.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(item => item.Tag as string == "TrayConnections");
        flyout.Opening += (_, _) => RebuildTrayConnections();
        App.Current.Services.Get<IConnectionRepository>().Changed += (_, _) => _dispatcher.TryEnqueue(RebuildTrayConnections);
        RebuildTrayConnections();
    }

    /// <summary>One submenu per connection: Ativar 1 h / 4 h / até o fim do dia / Desativar. A check marks the active ones.</summary>
    private void RebuildTrayConnections()
    {
        if (_trayConnections is null)
        {
            return;
        }

        _trayConnections.Items.Clear();
        var connections = Tray.GetConnections();
        if (connections.Count == 0)
        {
            _trayConnections.Items.Add(new MenuFlyoutItem { Text = Loc.Get("Shell", "TrayNoConnections"), IsEnabled = false });
            return;
        }

        foreach (var connection in connections)
        {
            var submenu = new MenuFlyoutSubItem { Text = connection.Name };
            if (connection.IsActive)
            {
                submenu.Icon = new FontIcon { Glyph = "\uE73E" };
            }

            submenu.Items.Add(TrayAction("TrayActivateOneHour", true, () => Tray.Activate(connection.Id, ActivationOption.OneHour)));
            submenu.Items.Add(TrayAction("TrayActivateFourHours", true, () => Tray.Activate(connection.Id, ActivationOption.FourHours)));
            submenu.Items.Add(TrayAction("TrayActivateEndOfDay", true, () => Tray.Activate(connection.Id, ActivationOption.EndOfDay)));
            submenu.Items.Add(TrayAction("TrayDeactivate", connection.IsActive, () => Tray.Deactivate(connection.Id)));
            _trayConnections.Items.Add(submenu);
        }
    }

    private static MenuFlyoutItem TrayAction(string key, bool enabled, Action action)
    {
        var item = new MenuFlyoutItem { Text = Loc.Get("Shell", key), IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void UpdateTrayIcon() =>
        TrayIcon.IconSource = new BitmapImage(new Uri($"ms-appx:///Assets/{Status.TrayIconFile}"));

    /// <summary>Default size about 1200 x 780 DIP, centered on the work area of the display.</summary>
    private void PlaceWindow()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(DefaultWidth * _scale), area.Width - 80);
        var height = Math.Min((int)(DefaultHeight * _scale), area.Height - 80);
        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2,
            width,
            height));
    }

    /// <summary>
    /// Enforces the minimum size (OverlappedPresenter has no minimum-size property in Windows App SDK 2.7, so the
    /// window is resized back when it gets smaller).
    /// </summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange)
        {
            return;
        }

        var minWidth = (int)(MinimumWidth * _scale);
        var minHeight = (int)(MinimumHeight * _scale);
        var size = sender.Size;
        if (size.Width < minWidth || size.Height < minHeight)
        {
            sender.Resize(new SizeInt32(Math.Max(size.Width, minWidth), Math.Max(size.Height, minHeight)));
        }
    }

    /// <summary>
    /// With "close to tray" on, the close button only hides the window, after asking about a transaction open in the Console
    /// (it would keep its locks out of sight). Otherwise it quits (same as "Sair").
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (_settings.Load().CloseToTray)
        {
            _ = HideAsync(sender);
        }
        else
        {
            _ = App.Current.ShutdownAsync();
        }
    }

    private static async Task HideAsync(AppWindow window)
    {
        if (await App.Current.Services.Get<ConsoleService>().LeaveAsync(ConsoleTransactionCause.AppClose))
        {
            window.Hide();
        }
    }
}
