using Doorman.App.ViewModels;
using Doorman.Assistant;
using Doorman.ClientConfig;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.Mcp;
using Doorman.Providers;
using Doorman.Security;
using Doorman.SqlAnalysis;
using Doorman.Storage;
using Doorman.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Serilog;

namespace Doorman.App.Services;

/// <summary>Composition root. Built once at startup; pages and view models resolve services from it.</summary>
internal sealed class AppServices : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private AppServices(ServiceProvider provider, string dataDirectory)
    {
        _provider = provider;
        DataDirectory = dataDirectory;
    }

    public static AppServices Current { get; private set; } = null!;

    public string DataDirectory { get; }

    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

    /// <param name="dataDirectory">Folder of doorman.db and the logs.</param>
    /// <param name="portOverride">"--port": MCP port for this run only, never saved.</param>
    /// <param name="clientConfigRoot">"--client-config-root": fake user folder for the AI tools' config files; no CLI is called.</param>
    /// <remarks>Called on the UI thread (the clipboard is bound to its dispatcher).</remarks>
    public static AppServices Create(string dataDirectory, int? portOverride = null, string? clientConfigRoot = null)
    {
        var database = new DoormanDatabase(Path.Combine(dataDirectory, Services.DataDirectory.DatabaseFileName));
        database.Initialize();

        var serilog = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(dataDirectory, "logs", "doorman-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddSerilog(serilog, dispose: true));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(database);

        // Storage
        services.AddSingleton<IVaultKeyStore, SqliteVaultKeyStore>();
        services.AddSingleton<SqliteConnectionRepository>();
        services.AddSingleton<IConnectionRepository>(provider => provider.GetRequiredService<SqliteConnectionRepository>());
        services.AddSingleton<SqliteClientRepository>();
        services.AddSingleton<IClientRepository>(provider => provider.GetRequiredService<SqliteClientRepository>());
        services.AddSingleton<IHistoryRepository, SqliteHistoryRepository>();
        services.AddSingleton<SqliteSavedQueryRepository>();
        services.AddSingleton<ISavedQueryRepository>(provider => provider.GetRequiredService<SqliteSavedQueryRepository>());
        services.AddSingleton<IEventLog, SqliteEventLog>();
        services.AddSingleton<SqliteSettingsStore>();
        services.AddSingleton<ISettingsStore>(provider => portOverride is { } port
            ? new PortOverrideSettingsStore(provider.GetRequiredService<SqliteSettingsStore>(), port)
            : provider.GetRequiredService<SqliteSettingsStore>());

        // AI tool configuration files (a fake root keeps every path, and every CLI call, out of the real ones)
        services.AddSingleton(new ClientConfigService(
            clientConfigRoot is null
                ? ClientConfigEnvironment.ForCurrentUser()
                : ClientConfigEnvironment.ForRoot(clientConfigRoot),
            Path.Combine(AppContext.BaseDirectory, "Doorman.Bridge.exe"),
            TimeProvider.System));

        // Security and analysis
        services.AddSingleton<IVault, Vault>();
        services.AddSingleton<IClientTokenService, ClientTokenService>();
        services.AddSingleton<IConnectionPackageService, ConnectionPackageService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<JsonExportService>();
        services.AddSingleton<IJsonExportService>(provider => provider.GetRequiredService<JsonExportService>());
        services.AddSingleton<JsonExporter>();
        services.AddSingleton<ISqlAnalyzer, SqlAnalyzer>();

        // Plain-text passwords (JSON export, "Copiar senha"): only through the interface, after re-authentication.
        // The clipboard clear outlives the Conexões screen, so it is a singleton.
        services.AddSingleton<PlaintextAccessGuard>();
        services.AddSingleton<ISecretClipboard>(new WindowsSecretClipboard(DispatcherQueue.GetForCurrentThread()));
        services.AddSingleton<PasswordClipboard>();

        // Databases
        services.AddSingleton<OracleProvider>();
        services.AddSingleton<SqlServerProvider>();
        services.AddSingleton<PostgreSqlProvider>();
        services.AddSingleton<MySqlProvider>();
        services.AddSingleton<IDatabaseProviderFactory, DatabaseProviderFactory>();

        // Gateway and MCP
        services.AddSingleton<IGatewayControl, GatewayControl>();
        services.AddSingleton<IApprovalBroker, ApprovalBroker>();
        services.AddSingleton<GrantKeeper>();
        services.AddSingleton<IActivityMonitor, ActivityMonitor>();
        services.AddSingleton<IQueryGateway, QueryGateway>();
        services.AddSingleton<IMcpServer, DoormanMcpServer>();

        // SQL Console: owner-only, in the app, never over MCP
        services.AddSingleton<IConsoleWriteConfirmer, ConsoleWriteConfirmer>();
        services.AddSingleton<IConsoleTransactionPrompt, ConsoleTransactionPrompt>();
        services.AddSingleton(new ConsoleServiceOptions(Loc.Get("Console", "HistoryClientName")));
        services.AddSingleton<ConsoleService>();
        services.AddSingleton<ConsoleCatalog>();
        services.AddSingleton(provider => new ConsoleWorkspace(
            Path.Combine(dataDirectory, "console"), provider.GetRequiredService<ILogger<ConsoleWorkspace>>()));

        // AI assistant: owner-only, off by default, never over MCP
        services.AddSingleton<IAssistantStore, SqliteAssistantStore>();
        services.AddSingleton<AssistantKeys>();
        services.AddSingleton(new AssistantServiceOptions(Loc.Get("History", "AssistantClientName")));
        services.AddSingleton<AssistantService>();

        // Backup: full file (collect and restore) and the daily copy of the database
        services.AddSingleton<BackupManager>();
        services.AddSingleton<AutoBackupService>();
        services.AddSingleton<AutoBackupScheduler>();

        // App background services
        services.AddSingleton<VaultLocker>();
        services.AddSingleton<IdleLockMonitor>();
        services.AddSingleton<HistoryJanitor>();
        services.AddSingleton<AppEventWiring>();
        services.AddSingleton(UpdatePolicy.ForCurrentProcess());
        services.AddSingleton<UpdateService>();

        // UI: shared state (created once), then screens (new instance per page)
        services.AddSingleton<ThemeService>();
        services.AddSingleton<AppStatusViewModel>();
        services.AddSingleton<ConnectionActivator>();
        services.AddSingleton<TrayViewModel>();
        services.AddSingleton<ApprovalDecisions>();
        services.AddSingleton<ApprovalNotifier>();
        services.AddSingleton<ApprovalPresenter>();
        services.AddTransient<ShellViewModel>();
        services.AddTransient<SetupViewModel>();
        services.AddTransient<UnlockViewModel>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<ConnectionsViewModel>();
        services.AddTransient<ConnectionEditorViewModel>();
        services.AddTransient<PermissionsViewModel>();
        services.AddTransient<ClientsViewModel>();
        services.AddTransient<SavedQueriesViewModel>();
        services.AddTransient<ConsoleViewModel>();
        services.AddTransient<ActivityViewModel>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<AssistantSettingsViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<ConnectionExportViewModel>();
        services.AddTransient<JsonExportViewModel>();
        services.AddTransient<ConnectionImportViewModel>();
        services.AddTransient<TnsImportViewModel>();

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Current = new AppServices(provider, dataDirectory);
        return Current;
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
