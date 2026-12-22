using Doorman.Core;
using Doorman.Security;
using Doorman.SqlAnalysis;
using Doorman.Storage;
using Doorman.Storage.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Doorman.Assistant.Tests;

/// <summary>The assistant over a real vault and a real SQLite file, with fake HTTP, database and clock.</summary>
internal sealed class AssistantFixture : IDisposable
{
    public const string ApiKey = "sk-chave-secreta-123";
    public const string Password = "senha-leitura";
    public const string WritePassword = "senha-escrita";
    public const string Sql = "SELECT ID, NOME FROM PEDIDOS";

    private readonly TestDatabase _test = new();

    public AssistantFixture()
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero));
        Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(-3), "test", "test"));
        Vault = new Vault(new SqliteVaultKeyStore(_test.Database), iterations: 1000);
        Vault.Initialize("senha-mestra-forte");
        Settings = new SqliteSettingsStore(_test.Database);
        Connections = new SqliteConnectionRepository(_test.Database);
        History = new SqliteHistoryRepository(_test.Database);
        Store = new SqliteAssistantStore(_test.Database);
        Keys = new AssistantKeys(Vault, Store);
        Settings.Save(new AppSettings { AssistantEnabled = true, AssistantDailyLimit = 5 });
        Keys.Save(Settings.Load(), ApiKey);
        Connection = new ConnectionProfile
        {
            Name = "VENDAS_DEV",
            Description = "Base de vendas",
            Kind = DatabaseKind.Oracle,
            Environment = EnvironmentKind.Development,
            DataSource = "db.example.com:1521/vendas",
            TnsAlias = "VENDAS_ALIAS",
            Username = "IA_LEITURA",
            EncryptedPassword = Vault.Encrypt(Password),
            WriteUsername = "IA_ESCRITA",
            EncryptedWritePassword = Vault.Encrypt(WritePassword),
        };
        Connections.Save(Connection);
        Structure.Tables["PEDIDOS"] = Table("IA_LEITURA", "PEDIDOS");
        Service = new AssistantService(
            Vault, Settings, Connections, History, Store, Keys, new SqlAnalyzer(), Structure,
            new AssistantServiceOptions("Assistente"), Time, Logger, Http.Client());
    }

    public FakeTimeProvider Time { get; }
    public Vault Vault { get; }
    public SqliteSettingsStore Settings { get; }
    public SqliteConnectionRepository Connections { get; }
    public SqliteHistoryRepository History { get; }
    public SqliteAssistantStore Store { get; }
    public AssistantKeys Keys { get; }
    public ConnectionProfile Connection { get; private set; }
    public FakeStructure Structure { get; } = new();
    public FakeHttp Http { get; } = new();
    public ListLogger Logger { get; } = new();
    public AssistantService Service { get; }

    public IReadOnlyList<HistoryEntry> Entries => History.Query(new HistoryFilter()).Items;

    public static TableDescription Table(string schema, string name) => new()
    {
        Schema = schema,
        Name = name,
        Type = "TABLE",
        Comment = "comentario da tabela",
        Columns =
        [
            new ColumnDescription { Name = "ID", DataType = "NUMBER", Precision = 10, Comment = "comentario da coluna" },
            new ColumnDescription { Name = "NOME", DataType = "VARCHAR2", Length = 60, IsNullable = true },
        ],
        PrimaryKey = ["ID"],
    };

    public void Change(Func<AppSettings, AppSettings> change) => Settings.Save(change(Settings.Load()));

    public void ChangeConnection(Func<ConnectionProfile, ConnectionProfile> change)
    {
        Connection = change(Connection);
        Connections.Save(Connection);
    }

    public AssistantRequest Request(string sql = Sql, AssistantTask task = AssistantTask.Review) =>
        new() { Task = task, ConnectionId = Connection.Id, Sql = sql };

    public Task<AssistantPreparedRequest> PrepareAsync(AssistantRequest? request = null) =>
        Service.PrepareAsync(request ?? Request(), CancellationToken.None);

    public async Task<AssistantAnswer> SendAsync(IProgress<string>? progress = null, CancellationToken token = default) =>
        await Service.SendAsync(await PrepareAsync(), progress, token);

    public static async Task<AssistantError> ErrorOf(Func<Task> action) =>
        (await Assert.ThrowsAsync<AssistantException>(action)).Error;

    public void Dispose()
    {
        Service.Dispose();
        _test.Dispose();
    }

    public sealed class ListLogger : ILogger<AssistantService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }

    /// <summary>Unlike Progress, reports on the calling thread, in order.</summary>
    public sealed class ListProgress(Action<string>? onText = null) : IProgress<string>
    {
        public List<string> Items { get; } = [];

        public void Report(string value)
        {
            Items.Add(value);
            onText?.Invoke(value);
        }
    }
}
