using System.Runtime.InteropServices;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Doorman.App;

public partial class App : Application
{
    private DispatcherQueue? _dispatcher;
    private bool _shuttingDown;
    private bool _askingToQuit;

    public App()
    {
        // The UI is Portuguese-only; do not depend on the Windows display language.
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = "pt-BR";
        InitializeComponent();
    }

    public static new App Current => (App)Application.Current;

    public MainWindow? Window { get; private set; }

    internal AppServices Services { get; private set; } = null!;

    /// <summary>True when the process was started with --minimized (e.g. by "Iniciar com o Windows").</summary>
    public bool StartedMinimized { get; private set; }

    /// <summary>
    /// Navigation tag the shell opens on once (from "--open &lt;PageTag&gt;" or set by the setup wizard to "Connections").
    /// ShellPage clears it after use.
    /// </summary>
    public string? StartPage { get; set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        var commandLine = Environment.GetCommandLineArgs();
        var dataDirectory = DataDirectory.Resolve(commandLine);
        if (!DataDirectory.IsWritable(dataDirectory))
        {
            ShowFatalError(Loc.Format("Shell", "DataDirectoryNotWritable", dataDirectory));
            Exit();
            return;
        }

        if (DataDirectory.GetValue(commandLine, "--tns-root") is { Length: > 0 } tnsRoot)
        {
            Doorman.Providers.TnsCatalog.RootOverride = Path.GetFullPath(tnsRoot);
        }

        Services = AppServices.Create(
            dataDirectory,
            DataDirectory.GetPort(commandLine),
            DataDirectory.GetValue(commandLine, "--client-config-root"));
        if (DataDirectory.HasArgument(commandLine, "--dev-seed"))
        {
            DevSeeder.SeedIfEmpty(Services);
        }

        StartPage = DataDirectory.GetValue(commandLine, "--open");
        Services.Get<AppEventWiring>().Start();

        // Grants end when the vault locks or Doorman pauses.
        Services.Get<GrantKeeper>().Start();

        var vault = Services.Get<IVault>();
        if (vault.State == VaultState.Locked && vault.UnlocksWithWindows)
        {
            vault.TryUnlockWithWindows();
        }

        var settings = Services.Get<ISettingsStore>().Load();
        StartedMinimized = DataDirectory.HasArgument(commandLine, "--minimized") || settings.StartMinimized;

        Window = new MainWindow();
        Services.Get<ApprovalPresenter>().Start(Window);
        if (!StartedMinimized)
        {
            Window.Activate();
        }

        if (settings.StartServerWithApp)
        {
            _ = Services.Get<IMcpServer>().StartAsync();
        }

        Services.Get<IdleLockMonitor>().Start();
        Services.Get<HistoryJanitor>().Start();
        Services.Get<AutoBackupScheduler>().Start();
        Services.Get<UpdateService>().Start();

        // A second Doorman.exe redirects its activation here (see Program.cs): show the window.
        AppInstance.GetCurrent().Activated += (_, _) => _dispatcher.TryEnqueue(ShowWindow);
    }

    /// <summary>Brings the main window to the front (also used by the tray icon and notifications).</summary>
    public void ShowWindow()
    {
        if (Window is null)
        {
            return;
        }

        Window.AppWindow.Show();
        if (Window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Window.Activate();
    }

    /// <summary>
    /// Stops the MCP server, releases resources and ends the process ("Sair"). With a transaction open in the Console it asks
    /// first, and <paramref name="canCancel"/> says whether the owner may stay.
    /// </summary>
    public async Task ShutdownAsync(bool canCancel = true)
    {
        if (_shuttingDown || _askingToQuit)
        {
            return;
        }

        var console = Services.Get<ConsoleService>();
        if (console.Transaction is not null)
        {
            _askingToQuit = true;
            try
            {
                // "Sair" in the tray menu may come with the window hidden: the question needs it.
                ShowWindow();
                if (!await console.LeaveAsync(canCancel ? ConsoleTransactionCause.AppClose : ConsoleTransactionCause.AppUpdate))
                {
                    return;
                }
            }
            finally
            {
                _askingToQuit = false;
            }
        }

        _shuttingDown = true;
        try
        {
            // Grants live in memory only and end with the app.
            Services.Get<GrantKeeper>().RevokeAll();
            await Services.Get<IMcpServer>().StopAsync();
            await Services.DisposeAsync();
        }
        finally
        {
            Exit();
        }
    }

    private static void ShowFatalError(string message) => MessageBox(IntPtr.Zero, message, "Doorman", 0x10);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);
}
