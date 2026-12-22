using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Doorman.SqlAnalysis.Completion;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// The suggestions and marks of the Console (phase 4.4) end to end: the real catalog queries, provider and analyzer on a real
/// SQL Server (LocalDB), a real PostgreSQL and a real MySQL or MariaDB.
/// </summary>
public sealed class ConsoleCatalogIntegrationTests
{
    private sealed class Harness : IDisposable
    {
        private readonly FakeVault _vault = new();
        private readonly FakeConnectionRepository _connections = new();

        public Harness(IDatabaseProvider provider, ConnectionProfile profile, string? password = null)
        {
            Profile = password is null ? profile : profile with { EncryptedPassword = _vault.Encrypt(password) };
            _connections.Add(Profile);
            var providers = new One(provider);
            Service = new ConsoleService(
                _vault,
                _connections,
                new SqlAnalyzer(),
                providers,
                new FakeHistory(),
                new FakeSettings(),
                new Yes(),
                new ConsoleServiceOptions("Você (Console)"),
                TimeProvider.System,
                NullLogger<ConsoleService>.Instance);
            Catalog = new ConsoleCatalog(_vault, _connections, providers, Service, TimeProvider.System, NullLogger<ConsoleCatalog>.Instance);
            Catalog.Changed += (_, change) =>
            {
                if (change.State != ConsoleCatalogState.Updated)
                {
                    Last = change.State;
                    _finished.Release();
                }
            };
        }

        private readonly SemaphoreSlim _finished = new(0);

        public ConnectionProfile Profile { get; }

        public ConsoleService Service { get; }

        public ConsoleCatalog Catalog { get; }

        private ConsoleCatalogState? Last { get; set; }

        public async Task LoadAsync()
        {
            Catalog.Prepare(Profile.Id);
            await LoadedAsync();
        }

        public async Task LoadedAsync()
        {
            Assert.True(await _finished.WaitAsync(TimeSpan.FromSeconds(60)), "The names did not load.");
            Assert.Equal(ConsoleCatalogState.Loaded, Last);
        }

        public async Task<IReadOnlyList<SqlSuggestion>> CompleteAsync(string marked)
        {
            var offset = marked.IndexOf('|', StringComparison.Ordinal);
            for (var tries = 0; ; tries++)
            {
                var result = await Catalog.CompleteAsync(Profile.Id, marked.Remove(offset, 1), offset, false, CancellationToken.None);
                if (result.Missing.Count == 0 || tries == 20)
                {
                    return result.Items;
                }

                await Task.Delay(250); // a cold LocalDB may take longer than a suggestion waits
            }
        }

        public async Task<string[]> LabelsAsync(string marked) => (await CompleteAsync(marked)).Select(item => item.Label).ToArray();

        public async Task<string[]> UnknownAsync(string sql) =>
            (await Catalog.CheckAsync(Profile.Id, sql, CancellationToken.None))
                .Where(problem => problem.Kind == SqlProblemKind.UnknownTable).Select(problem => problem.Name!).ToArray();

        public void Dispose() => Catalog.Dispose();

        private sealed class One(IDatabaseProvider provider) : IDatabaseProviderFactory
        {
            public IReadOnlyCollection<DatabaseKind> SupportedKinds => [provider.Kind];

            public IDatabaseProvider Get(DatabaseKind kind) => kind == provider.Kind ? provider : throw new NotSupportedException();
        }

        private sealed class Yes : IConsoleWriteConfirmer
        {
            public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken) => Task.FromResult(true);
        }
    }

    private static Harness SqlServer(TempDatabase db) => new(
        new SqlServerProvider(),
        new ConnectionProfile
        {
            Name = "LOCALDB_CATALOG",
            Kind = DatabaseKind.SqlServer,
            DataSource = LocalDb.Instance,
            Database = db.Name,
            UseWindowsAuthentication = true,
        });

    [LocalDbFact]
    public async Task Sql_server_suggestions_come_from_the_real_catalog()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE PEDIDOS (ID INT PRIMARY KEY, ITEM_ID INT NOT NULL REFERENCES ITEMS (ID), TOTAL DECIMAL(10, 2), [Valor Bruto] INT)");
        await db.RunAsync("CREATE SCHEMA estoque");
        await db.RunAsync("CREATE TABLE estoque.LOTES (A INT, B INT, C NVARCHAR(20), PRIMARY KEY (A, B))");
        await db.RunAsync("CREATE TABLE estoque.SALDOS (LA INT, LB INT, FOREIGN KEY (LA, LB) REFERENCES estoque.LOTES (A, B))");
        await db.RunAsync("CREATE VIEW V_ITEMS AS SELECT NAME FROM ITEMS");
        await db.RunAsync("CREATE SYNONYM APELIDO FOR estoque.LOTES");
        await db.RunAsync("CREATE PROCEDURE FECHA_MES AS SELECT 1");
        await db.RunAsync("CREATE FUNCTION SOMA (@a INT) RETURNS INT AS BEGIN RETURN @a END");
        await db.RunAsync("CREATE FUNCTION LISTA (@a INT) RETURNS TABLE AS RETURN SELECT @a AS A");
        using var harness = SqlServer(db);
        await harness.LoadAsync();

        var tables = await harness.CompleteAsync("SELECT * FROM |");
        Assert.Equal(
            ["APELIDO", "ITEMS", "PEDIDOS", "V_ITEMS"],
            tables.Where(item => item.Kind is SqlSuggestionKind.Table or SqlSuggestionKind.View or SqlSuggestionKind.Synonym).Take(4).Select(item => item.Insert));
        Assert.Contains("estoque.LOTES", tables.Select(item => item.Insert));
        Assert.Contains("LISTA", tables.Select(item => item.Insert));
        Assert.Equal(["LOTES", "SALDOS"], await harness.LabelsAsync("SELECT * FROM estoque.|"));

        var columns = await harness.CompleteAsync("SELECT p.| FROM PEDIDOS p");
        Assert.Equal(["ID", "ITEM_ID", "TOTAL", "[Valor Bruto]"], columns.Select(item => item.Insert));
        Assert.Equal(["int", "int", "decimal(10,2)", "int"], columns.Select(item => item.Detail));
        Assert.Equal(SqlSuggestionKind.KeyColumn, columns[0].Kind);
        Assert.Equal(["A", "B", "C"], await harness.LabelsAsync("SELECT x.| FROM APELIDO x"));
        Assert.Equal(["NAME"], await harness.LabelsAsync("SELECT v.| FROM V_ITEMS v"));

        Assert.Equal("p.ITEM_ID = i.ID", (await harness.CompleteAsync("SELECT * FROM ITEMS i JOIN PEDIDOS p ON |"))[0].Insert);
        Assert.Equal(
            "s.LA = l.A AND s.LB = l.B",
            (await harness.CompleteAsync("SELECT * FROM estoque.LOTES l JOIN estoque.SALDOS s ON |"))[0].Insert);
        Assert.Equal(["FECHA_MES"], (await harness.CompleteAsync("EXEC FEC|")).Select(item => item.Insert));
        Assert.Contains("dbo.SOMA", (await harness.CompleteAsync("SELECT SOM| FROM ITEMS")).Select(item => item.Insert));
    }

    [LocalDbFact]
    public async Task Sql_server_marks_only_tables_that_do_not_exist()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE SCHEMA estoque");
        await db.RunAsync("CREATE TABLE estoque.LOTES (A INT)");
        await db.RunAsync("CREATE SYNONYM APELIDO FOR ITEMS");
        using var harness = SqlServer(db);
        await harness.LoadAsync();

        Assert.Equal(["NADA"], await harness.UnknownAsync("SELECT * FROM NADA"));
        Assert.Equal(["dbo.NADA", "estoque.NADA"], await harness.UnknownAsync("SELECT * FROM dbo.NADA n JOIN estoque.NADA m ON 1 = 1"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM items i JOIN APELIDO a ON 1 = 1 JOIN [estoque].[lotes] l ON 1 = 1"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM sys.tables t JOIN INFORMATION_SCHEMA.TABLES i ON 1 = 1 JOIN sysobjects o ON 1 = 1"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM master.dbo.spt_values"));

        // Created by somebody else after the names were read.
        await db.RunAsync("CREATE TABLE NOVA (ID INT)");
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM NOVA"));

        // Created here: the names are read again.
        var ran = await harness.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = harness.Profile.Id, Sql = "CREATE TABLE NADA (ID INT)" }, CancellationToken.None);
        Assert.True(ran.IsSuccess, ran.Detail);
        await harness.LoadedAsync();
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM NADA"));
        Assert.Equal(["ID"], await harness.LabelsAsync("SELECT n.| FROM NADA n"));
    }

    [PostgreSqlFact]
    public async Task PostgreSql_suggestions_and_marks_come_from_the_real_catalog()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE pedidos (id integer PRIMARY KEY, item_id integer NOT NULL REFERENCES items (id), total numeric(10, 2), \"Valor Bruto\" integer)");
        await db.RunAsync("CREATE SCHEMA estoque");
        await db.RunAsync("CREATE TABLE estoque.lotes (a integer, b integer, PRIMARY KEY (a, b))");
        await db.RunAsync("CREATE TABLE estoque.saldos (la integer, lb integer, FOREIGN KEY (la, lb) REFERENCES estoque.lotes (a, b))");
        await db.RunAsync("CREATE PROCEDURE fecha_mes() LANGUAGE sql AS $$ SELECT 1 $$");
        using var harness = new Harness(new PostgreSqlProvider(), PostgreSqlServer.Profile(db.Name), PostgreSqlServer.AdminPassword);
        await harness.LoadAsync();

        var tables = (await harness.CompleteAsync("select * from |")).Select(item => item.Insert).ToArray();
        Assert.Equal(["item_names", "items", "pedidos"], tables[..3]);
        Assert.Contains("estoque.lotes", tables);
        var columns = await harness.CompleteAsync("select p.| from pedidos p");
        Assert.Equal(["id", "item_id", "total", "\"Valor Bruto\""], columns.Select(item => item.Insert));
        Assert.Equal("numeric(10,2)", columns[2].Detail);
        Assert.Equal(SqlSuggestionKind.KeyColumn, columns[0].Kind);
        Assert.Equal("p.item_id = i.id", (await harness.CompleteAsync("select * from items i join pedidos p on |"))[0].Insert);
        Assert.Equal(
            "s.la = l.a and s.lb = l.b",
            (await harness.CompleteAsync("select * from estoque.lotes l join estoque.saldos s on |"))[0].Insert);
        Assert.Contains("fecha_mes", (await harness.CompleteAsync("call fec|")).Select(item => item.Insert));

        Assert.Equal(["nada"], await harness.UnknownAsync("SELECT * FROM nada"));
        Assert.Equal(["estoque.nada"], await harness.UnknownAsync("SELECT * FROM estoque.nada"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM Items, pg_class, information_schema.tables, estoque.lotes"));
        await db.RunAsync("CREATE TABLE nova (id integer)");
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM nova"));
    }

    private static Harness MySql(string database) =>
        new(new MySqlProvider(), MySqlServer.Profile(database), MySqlServer.Admin.Password);

    [MySqlFact]
    public async Task MySql_suggestions_come_from_the_real_catalog()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var other = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync(
            "CREATE TABLE pedidos (id INT PRIMARY KEY, item_id INT NOT NULL, total DECIMAL(10, 2), `Valor Bruto` INT, situacao ENUM('aberto', 'fechado'), "
            + "CONSTRAINT fk_item FOREIGN KEY (item_id) REFERENCES items (id)) ENGINE = InnoDB");
        await other.RunAsync("CREATE TABLE lotes (b INT, a INT, c VARCHAR(20), PRIMARY KEY (a, b)) ENGINE = InnoDB");
        await other.RunAsync("CREATE TABLE saldos (lb INT, la INT, FOREIGN KEY (la, lb) REFERENCES lotes (a, b)) ENGINE = InnoDB");
        using var harness = MySql(db.Name);
        await harness.LoadAsync();

        // The current database first, without its name; then the others, with it.
        var tables = (await harness.CompleteAsync("SELECT * FROM |")).Where(item => item.Kind is SqlSuggestionKind.Table or SqlSuggestionKind.View).ToArray();
        Assert.Equal(["item_names", "items", "pedidos"], tables.Take(3).Select(item => item.Insert));
        Assert.Equal([SqlSuggestionKind.View, SqlSuggestionKind.Table, SqlSuggestionKind.Table], tables.Take(3).Select(item => item.Kind));
        Assert.Contains($"{other.Name}.lotes", (await harness.CompleteAsync("SELECT * FROM lot|")).Select(item => item.Insert));
        Assert.Equal(["item_names", "items", "lotes", "saldos"], await harness.LabelsAsync($"SELECT * FROM {other.Name}.|"));

        var columns = await harness.CompleteAsync("SELECT p.| FROM pedidos p");
        Assert.Equal(["id", "item_id", "total", "`Valor Bruto`", "situacao"], columns.Select(item => item.Insert));
        Assert.StartsWith("int", columns[0].Detail);
        Assert.Equal("decimal(10,2)", columns[2].Detail);
        Assert.Equal("enum", columns[4].Detail);
        Assert.Equal([SqlSuggestionKind.KeyColumn, SqlSuggestionKind.Column], columns.Take(2).Select(item => item.Kind));
        Assert.Equal(["name"], await harness.LabelsAsync("SELECT v.| FROM item_names v"));

        // Several tables in one request, and a key of two columns that are not in the order of the table.
        Assert.Equal(["b", "a", "c"], await harness.LabelsAsync($"SELECT l.| FROM {other.Name}.lotes l JOIN pedidos p JOIN items i"));
        Assert.Equal("p.item_id = i.id", (await harness.CompleteAsync("UPDATE items i JOIN pedidos p ON |"))[0].Insert);
        Assert.Equal(
            "s.la = l.a AND s.lb = l.b",
            (await harness.CompleteAsync($"SELECT * FROM {other.Name}.lotes l JOIN {other.Name}.saldos s ON |"))[0].Insert);

        var called = (await harness.CompleteAsync("CALL |")).Select(item => item.Insert).ToArray();
        Assert.Contains("all_items", called);
        Assert.DoesNotContain("add_one", called);
        Assert.Contains("add_one", (await harness.CompleteAsync("SELECT add_| FROM items")).Select(item => item.Insert));
    }

    [MySqlFact]
    public async Task MySql_marks_only_tables_that_do_not_exist()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var other = await TempMySqlDatabase.CreateAsync();
        using var harness = MySql(db.Name);
        await harness.LoadAsync();

        Assert.Equal(["nada"], await harness.UnknownAsync("SELECT * FROM nada"));
        Assert.Equal([$"{other.Name}.nada"], await harness.UnknownAsync($"SELECT * FROM {other.Name}.nada n JOIN {other.Name}.items i ON 1 = 1"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM ITEMS i JOIN `item_names` n ON 1 = 1 JOIN information_schema.TABLES t ON 1 = 1"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM mysql.nada"));

        // Created by somebody else after the names were read.
        await db.RunAsync("CREATE TABLE nova (id INT)");
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM nova"));

        // Created here: the names are read again.
        var ran = await harness.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = harness.Profile.Id, Sql = "CREATE TABLE nada (id INT)" }, CancellationToken.None);
        Assert.True(ran.IsSuccess, ran.Detail);
        await harness.LoadedAsync();
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM nada"));
        Assert.Equal(["id"], await harness.LabelsAsync("SELECT n.| FROM nada n"));
    }

    [MySqlFact]
    public async Task MySql_without_a_database_nothing_is_marked()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        using var harness = MySql(string.Empty);
        await harness.LoadAsync();

        Assert.Contains($"{db.Name}.item_names", (await harness.CompleteAsync($"SELECT * FROM {db.Name}.item_n|")).Select(item => $"{db.Name}.{item.Insert}"));
        Assert.Empty(await harness.UnknownAsync("SELECT * FROM nada"));
        Assert.Equal([$"{db.Name}.nada"], await harness.UnknownAsync($"SELECT * FROM {db.Name}.nada"));
    }
}
