using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// MySQL provider against a real server (DOORMAN_TEST_MYSQL): read-only transactions, writes and their limits, parameters,
/// plan and estimate, metadata, source, values, and the write user through the gateway.
/// </summary>
public sealed class MySqlProviderTests
{
    private static readonly MySqlProvider Provider = new();

    private static readonly ClientContext Client = new() { ClientId = Guid.NewGuid(), Name = "Claude Code" };

    private static ConnectionProfile Profile(TempMySqlDatabase db) => MySqlServer.Profile(db.Name);

    private static string? Password => MySqlServer.Admin.Password;

    private static SqlStatement Statement(string text, StatementKind kind, params string[] tables) =>
        new() { Text = text, Kind = kind, ReferencedObjects = tables };

    private static Task<ExecutionResult> ExecuteAsync(
        TempMySqlDatabase db, bool readOnly, SqlStatement statement, Dictionary<string, object?>? parameters = null, int maxAffected = 100) =>
        Provider.ExecuteAsync(
            Profile(db),
            Password,
            new ExecutionRequest
            {
                ReadOnly = readOnly,
                Statements = [statement],
                Parameters = parameters ?? [],
                MaxAffectedRows = maxAffected,
            },
            CancellationToken.None);

    [MySqlFact]
    public async Task A_read_returns_rows()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var result = await ExecuteAsync(db, true, Statement("SELECT id, name FROM items ORDER BY id # ;", StatementKind.Select));

        Assert.False(result.Committed);
        var rows = Assert.Single(result.Statements).Result!;
        Assert.Equal(["id", "name"], rows.Columns.Select(c => c.Name));
        Assert.Equal([1L, "a"], rows.Rows[0]);
        Assert.Equal(3, rows.Rows.Count);
    }

    [MySqlFact]
    public async Task An_insert_in_a_read_only_request_is_refused_by_the_server()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var error = await Assert.ThrowsAsync<MySqlException>(
            () => ExecuteAsync(db, true, Statement("INSERT INTO items VALUES (10, 'x')", StatementKind.Insert, "items")));

        Assert.Equal(1792, error.Number);
        Assert.Equal("3", await db.ScalarAsync("SELECT COUNT(*) FROM items"));
    }

    [MySqlFact]
    public async Task Ddl_in_a_read_only_request_is_refused_by_the_server()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var error = await Record.ExceptionAsync(() => ExecuteAsync(db, true, Statement("DROP TABLE items", StatementKind.Ddl, "items")));

        Assert.Equal("1", await db.ScalarAsync(
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'items'"));
        Assert.Equal(1792, Assert.IsType<MySqlException>(error).Number);
    }

    [MySqlFact]
    public async Task A_connection_reused_after_a_read_can_write_and_after_a_write_cannot()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var profile = Profile(db);
        profile = profile with { ExtraOptions = profile.ExtraOptions + ";Maximum Pool Size=1" }; // always the same connection
        Task<ExecutionResult> RunAsync(bool readOnly, params SqlStatement[] statements) => Provider.ExecuteAsync(
            profile, Password, new ExecutionRequest { ReadOnly = readOnly, Statements = statements, MaxAffectedRows = 10 }, CancellationToken.None);
        var id = Statement("SELECT CONNECTION_ID()", StatementKind.Select);

        var read = await RunAsync(true, id);
        var write = await RunAsync(false, id, Statement("UPDATE items SET name = 'x' WHERE id = 1", StatementKind.Update, "items"));
        await Provider.DescribeTableAsync(profile, Password, "items", CancellationToken.None);
        await using (var transaction = await Provider.BeginTransactionAsync(profile, Password, CancellationToken.None))
        {
            await transaction.ExecuteAsync(
                new ExecutionRequest { Statements = [Statement("UPDATE items SET name = 'y' WHERE id = 2", StatementKind.Update, "items")], MaxAffectedRows = 10 },
                null,
                CancellationToken.None);
            var inside = await transaction.ExecuteAsync(
                new ExecutionRequest { ReadOnly = true, Statements = [Statement("SELECT name FROM items WHERE id = 2", StatementKind.Select)] },
                null,
                CancellationToken.None);
            Assert.Equal("y", inside.Result.Statements[0].Result!.Rows[0][0]);
            await transaction.CommitAsync();
        }

        var error = await Assert.ThrowsAsync<MySqlException>(
            () => RunAsync(true, Statement("INSERT INTO items VALUES (10, 'z')", StatementKind.Insert, "items")));

        Assert.Equal(read.Statements[0].Result!.Rows[0][0], write.Statements[0].Result!.Rows[0][0]);
        Assert.True(write.Committed);
        Assert.Equal(1792, error.Number);
        Assert.Equal("x,y,c", await db.ScalarAsync("SELECT GROUP_CONCAT(name ORDER BY id) FROM items"));
    }

    [MySqlFact]
    public async Task Two_statements_in_one_command_never_run()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
            () => ExecuteAsync(db, false, Statement("SELECT 1; DELETE FROM items", StatementKind.Select)));

        Assert.Equal("3", await db.ScalarAsync("SELECT COUNT(*) FROM items"));
    }

    [MySqlFact]
    public async Task The_session_mode_is_the_one_the_analyzer_assumes()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var row = (await ExecuteAsync(db, true, Statement("SELECT 'a\\'b', \"c\", @@sql_mode", StatementKind.Select)))
            .Statements[0].Result!.Rows[0];

        Assert.Equal("a'b", row[0]);
        Assert.Equal("c", row[1]);
        Assert.Equal("STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION", row[2]);
    }

    [MySqlFact]
    public async Task Writes_above_the_limit_are_rolled_back_and_within_it_committed()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var error = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(
            () => ExecuteAsync(db, false, Statement("DELETE FROM items", StatementKind.Delete, "items"), maxAffected: 2));

        // The second row already has the value: it still counts as reached.
        var result = await ExecuteAsync(
            db, false, Statement("UPDATE items SET name = 'b' WHERE id <= 2", StatementKind.Update, "items"));

        Assert.Equal(3, error.Actual);
        Assert.Equal("3", await db.ScalarAsync("SELECT COUNT(*) FROM items"));
        Assert.True(result.Committed);
        Assert.Equal(2, result.Statements[0].AffectedRows);
        Assert.Equal("b", await db.ScalarAsync("SELECT name FROM items WHERE id = 1"));
    }

    [MySqlFact]
    public async Task A_write_to_a_table_without_transactions_is_refused()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE notes (id INT PRIMARY KEY) ENGINE = MyISAM");
        await db.RunAsync("INSERT INTO notes VALUES (1)");

        var error = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
            () => ExecuteAsync(db, false, Statement("DELETE FROM notes", StatementKind.Delete, $"`{db.Name}`.`notes`")));

        Assert.Contains("MyISAM", error.Message);
        Assert.Equal("1", await db.ScalarAsync("SELECT COUNT(*) FROM notes"));
    }

    [MySqlFact]
    public async Task A_truncated_read_does_not_break_the_next_statement()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            MaxRows = 1,
            Statements =
            [
                Statement("SELECT a.id FROM items a, items b, items c, items d", StatementKind.Select),
                Statement("SELECT COUNT(*) FROM items", StatementKind.Select),
            ],
        };

        var result = await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None);

        Assert.True(result.Statements[0].Result!.Truncated);
        Assert.Equal(3L, result.Statements[1].Result!.Rows[0][0]);
    }

    [MySqlFact]
    public async Task Parameters_are_bound()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var result = await ExecuteAsync(
            db,
            true,
            Statement("SELECT name FROM items WHERE id = @id OR name = @name OR @id < 0 LIMIT @max", StatementKind.Select),
            new() { ["id"] = 2L, ["name"] = "x' OR '1'='1", ["max"] = 10L });

        Assert.Equal("b", Assert.Single(result.Statements[0].Result!.Rows)[0]);
    }

    [MySqlFact]
    public async Task A_procedure_returns_its_rows_and_ddl_runs()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var call = await ExecuteAsync(db, false, Statement("CALL all_items(@from)", StatementKind.Execute), new() { ["from"] = 2L });
        await ExecuteAsync(
            db, false, Statement("CREATE DEFINER = CURRENT_USER VIEW v AS SELECT id FROM items -- ;", StatementKind.Ddl, "v", "items"));

        Assert.Equal(2, call.Statements[0].Result!.Rows.Count);
        Assert.Equal("3", await db.ScalarAsync("SELECT COUNT(*) FROM v"));
    }

    [MySqlFact]
    public async Task The_write_preview_commits_only_when_confirmed()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            Statements = [Statement("UPDATE items SET name = 'p' WHERE id <= 2", StatementKind.Update, "items")],
        };

        var refused = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), Password, request, (_, _) => Task.FromResult(false), CancellationToken.None);
        Assert.False(refused.Committed);
        Assert.Equal("a", await db.ScalarAsync("SELECT name FROM items WHERE id = 1"));

        var confirmed = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), Password, request, (preview, _) => Task.FromResult(preview.Statements[0].AffectedRows == 2), CancellationToken.None);
        Assert.True(confirmed.Committed);
        Assert.Equal("p", await db.ScalarAsync("SELECT name FROM items WHERE id = 1"));
    }

    [MySqlFact]
    public async Task Plan_and_estimate_come_from_explain_and_run_nothing()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();

        var plan = await Provider.ExplainAsync(
            Profile(db), Password, Statement("SELECT * FROM items WHERE id > 1", StatementKind.Select), 30, CancellationToken.None);
        var select = await Provider.EstimateRowsAsync(
            Profile(db), Password, Statement("SELECT * FROM items", StatementKind.Select), 30, CancellationToken.None);
        var update = await Provider.EstimateRowsAsync(
            Profile(db), Password, Statement("UPDATE items SET name = 'x' WHERE id > 1", StatementKind.Update), 30, CancellationToken.None);

        Assert.Equal("PLAN", Assert.Single(plan.Columns).Name);
        Assert.Contains(plan.Rows, row => ((string)row[0]!).Contains("items", StringComparison.Ordinal));
        Assert.NotNull(select);
        Assert.NotNull(update);
        Assert.Equal("a", await db.ScalarAsync("SELECT name FROM items WHERE id = 1"));
    }

    [MySqlFact]
    public async Task Metadata_lists_describes_and_finds()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync(
            "CREATE TABLE orders (id INT AUTO_INCREMENT PRIMARY KEY, item_id INT, qty DECIMAL(10,2), notes LONGTEXT, " +
            "INDEX orders_item (item_id, qty), CONSTRAINT orders_fk FOREIGN KEY (item_id) REFERENCES items (id))");
        var profile = Profile(db);

        var tables = await Provider.ListTablesAsync(profile, Password, db.Name, "%", 50, CancellationToken.None);
        var all = await Provider.ListTablesAsync(profile, Password, null, "ITEM%", 5000, CancellationToken.None);
        var items = await Provider.DescribeTableAsync(profile, Password, "items", CancellationToken.None);
        var orders = await Provider.DescribeTableAsync(profile, Password, $"`{db.Name}`.`orders`", CancellationToken.None);
        var missing = await Provider.DescribeTableAsync(profile, Password, "`x; DROP TABLE items`", CancellationToken.None);
        var columns = await Provider.FindColumnsAsync(profile, Password, "%NAM%", db.Name, 10, CancellationToken.None);

        Assert.Contains(new TableInfo(db.Name, "items", "TABLE", null), tables);
        Assert.Contains(new TableInfo(db.Name, "item_names", "VIEW", null), tables);
        Assert.Contains(all, t => t.Schema == db.Name && t.Name == "items");
        Assert.Equal(["id", "name"], items!.Columns.Select(c => c.Name));
        Assert.Equal(50, items.Columns[1].Length);
        Assert.Equal("Item name", items.Columns[1].Comment);
        Assert.False(items.Columns[1].IsNullable);
        Assert.Equal(["id"], items.PrimaryKey);
        Assert.Equal(10, orders!.Columns[2].Precision);
        Assert.Equal(2, orders.Columns[2].Scale);
        var foreignKey = Assert.Single(orders.ForeignKeys);
        Assert.Equal(["item_id"], foreignKey.Columns);
        Assert.Contains(orders.Indexes, i => i.Name == "orders_item" && !i.IsUnique && i.Columns.SequenceEqual(["item_id", "qty"]));
        Assert.Null(missing);
        Assert.Contains(columns, c => c.Table == "items" && c.Column == "name");
    }

    [MySqlFact]
    public async Task Source_of_views_and_routines()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var profile = Profile(db);

        var view = await Provider.GetSourceAsync(profile, Password, "item_names", CancellationToken.None);
        var function = await Provider.GetSourceAsync(profile, Password, $"{db.Name}.add_one", CancellationToken.None);
        var procedure = await Provider.GetSourceAsync(profile, Password, "all_items", CancellationToken.None);
        var missing = await Provider.GetSourceAsync(profile, Password, "nothing_here", CancellationToken.None);

        Assert.Equal("VIEW", view!.Type);
        Assert.Contains(view.Lines, line => line.Contains("items", StringComparison.Ordinal));
        Assert.Equal("FUNCTION", function!.Type);
        Assert.Contains(function.Lines, line => line.Contains("x + 1", StringComparison.Ordinal));
        Assert.Equal("PROCEDURE", procedure!.Type);
        Assert.Null(missing);
    }

    [MySqlFact]
    public async Task Values_of_mysql_types_are_readable()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE kinds (d DATE, n DECIMAL(65,0), t TIME, b BIT(3), f TINYINT(1), u BIGINT UNSIGNED, g CHAR(36), y YEAR)");
        await using (var connection = new MySqlConnection(new MySqlConnectionStringBuilder(MySqlServer.Admin.ConnectionString) { Database = db.Name }.ConnectionString))
        {
            await connection.OpenAsync();
            // The server's default mode may refuse zero dates.
            await using var mode = new MySqlCommand("SET SESSION sql_mode = ''", connection);
            await mode.ExecuteNonQueryAsync();
            await using var insert = new MySqlCommand(
                "INSERT INTO kinds VALUES ('0000-00-00', '" + new string('9', 60) + "', '-26:03:04', b'101', 2, 18446744073709551615, " +
                "'00000000-0000-0000-0000-000000000001', 2026)",
                connection);
            await insert.ExecuteNonQueryAsync();
        }

        var row = (await ExecuteAsync(db, true, Statement("SELECT * FROM kinds", StatementKind.Select))).Statements[0].Result!.Rows[0];

        Assert.Equal("0000-00-00", row[0]);
        Assert.Equal(new string('9', 60), row[1]);
        Assert.Equal(new TimeSpan(-26, -3, -4), row[2]);
        Assert.Equal(5L, row[3]);
        Assert.Equal(2L, row[4]);
        Assert.Equal(18446744073709551615m, row[5]);
        Assert.Equal("00000000-0000-0000-0000-000000000001", row[6]);
        Assert.Equal(2026L, row[7]);
    }

    [MySqlFact]
    public async Task Reads_run_as_the_main_user_and_writes_as_the_write_user()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var reader = await db.CreateUserAsync("SELECT");
        var writer = await db.CreateUserAsync("SELECT, INSERT, UPDATE");
        var harness = new GatewayHarness();
        var profile = MySqlServer.Profile(db.Name, reader.User) with
        {
            EncryptedPassword = harness.Vault.Encrypt(reader.Password),
            WriteUsername = writer.User,
            EncryptedWritePassword = harness.Vault.Encrypt(writer.Password),
            IsEnabled = true,
            Permissions = PermissionSet.ReadOnly.With(SqlPermission.Insert, new PermissionRule(true, false)),
        };
        harness.Connections.Add(profile);

        var read = await harness.Gateway.RunQueryAsync(Client, "MY_TEST", "SELECT SUBSTRING_INDEX(USER(), '@', 1) AS who", null, default);
        var insert = await harness.Gateway.ExecuteSqlAsync(
            Client, "MY_TEST", "INSERT INTO items (id, name) VALUES (4, SUBSTRING_INDEX(USER(), '@', 1))", null, default);
        var refused = await harness.Gateway.RunQueryAsync(Client, "MY_TEST", "SELECT 1 /*! INTO OUTFILE 'x' */", null, default);
        var readerReport = await Provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForReads(profile), reader.Password, CancellationToken.None);
        var writerReport = await Provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForWrites(profile), writer.Password, CancellationToken.None);

        Assert.True(read.IsSuccess, read.Message);
        Assert.Equal(reader.User, read.Value!.Rows[0][0]);
        Assert.True(insert.IsSuccess, insert.Message);
        Assert.Equal(writer.User, await db.ScalarAsync("SELECT name FROM items WHERE id = 4"));
        Assert.False(refused.IsSuccess);
        Assert.False(readerReport.CanWrite);
        Assert.True(writerReport.CanWrite);
        Assert.Contains(writerReport.Findings, f => f.Contains("INSERT", StringComparison.Ordinal));
    }

    /// <summary>The real gateway, analyzer and MySQL provider, with in-memory storage.</summary>
    private sealed class GatewayHarness
    {
        public GatewayHarness()
        {
            Gateway = new QueryGateway(
                Vault,
                new GatewayControl(),
                Connections,
                new SqlAnalyzer(),
                new MySqlOnly(),
                new ApprovalBroker(TimeProvider.System),
                new ActivityMonitor(TimeProvider.System),
                new FakeHistory(),
                new FakeSavedQueries(),
                new FakeSettings(),
                TimeProvider.System,
                NullLogger<QueryGateway>.Instance);
        }

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public QueryGateway Gateway { get; }
    }

    private sealed class MySqlOnly : IDatabaseProviderFactory
    {
        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.MySql];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.MySql ? Provider : throw new NotSupportedException();
    }
}
