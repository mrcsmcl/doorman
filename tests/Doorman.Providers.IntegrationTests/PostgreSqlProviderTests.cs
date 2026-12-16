using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// PostgreSQL provider against a real server (DOORMAN_TEST_POSTGRES): read-only transactions, writes and their
/// limits, parameters, plan and estimate, metadata, source, values, and the write user through the gateway.
/// </summary>
public sealed class PostgreSqlProviderTests
{
    private static readonly PostgreSqlProvider Provider = new();

    private static readonly ClientContext Client = new() { ClientId = Guid.NewGuid(), Name = "Claude Code" };

    private static ConnectionProfile Profile(TempPgDatabase db) => PostgreSqlServer.Profile(db.Name);

    private static string? Password => PostgreSqlServer.AdminPassword;

    private static SqlStatement Statement(string text, StatementKind kind) => new() { Text = text, Kind = kind };

    [PostgreSqlFact]
    public async Task A_read_returns_rows_and_changes_nothing()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT id, name FROM items ORDER BY id", StatementKind.Select)],
        };

        var result = await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None);

        Assert.False(result.Committed);
        var rows = Assert.Single(result.Statements).Result!;
        Assert.Equal(["id", "name"], rows.Columns.Select(c => c.Name));
        Assert.Equal([1L, "a"], rows.Rows[0]);
        Assert.Equal(3, rows.Rows.Count);
    }

    [PostgreSqlFact]
    public async Task A_write_in_a_read_only_transaction_is_refused_by_the_server()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("INSERT INTO items VALUES (10, 'x')", StatementKind.Insert)],
        };

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, error.SqlState);
        Assert.Equal(3, await db.CountAsync());
    }

    [PostgreSqlFact]
    public async Task Two_statements_in_one_command_are_refused_by_the_server()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT 1; DELETE FROM items", StatementKind.Select)],
        };

        await Assert.ThrowsAnyAsync<NpgsqlException>(
            () => Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None));

        Assert.Equal(3, await db.CountAsync());
    }

    [PostgreSqlFact]
    public async Task Strings_follow_standard_conforming_strings()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync($"ALTER DATABASE \"{db.Name}\" SET standard_conforming_strings = off");
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT '\\' AS backslash", StatementKind.Select)],
        };

        var result = await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None);

        Assert.Equal("\\", result.Statements[0].Result!.Rows[0][0]);
    }

    [PostgreSqlFact]
    public async Task Writes_above_the_limit_are_rolled_back_and_within_it_committed()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var tooMany = new ExecutionRequest
        {
            MaxAffectedRows = 2,
            Statements = [Statement("DELETE FROM items", StatementKind.Delete)],
        };
        var fine = new ExecutionRequest
        {
            MaxAffectedRows = 5,
            Statements = [Statement("UPDATE items SET name = 'z' WHERE id = 2", StatementKind.Update)],
        };

        var error = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(
            () => Provider.ExecuteAsync(Profile(db), Password, tooMany, CancellationToken.None));
        var result = await Provider.ExecuteAsync(Profile(db), Password, fine, CancellationToken.None);

        Assert.Equal(3, error.Actual);
        Assert.Equal(3, await db.CountAsync());
        Assert.True(result.Committed);
        Assert.Equal(1, result.Statements[0].AffectedRows);
        Assert.Equal("z", await db.NameAsync(2));
    }

    [PostgreSqlFact]
    public async Task A_truncated_read_does_not_break_the_next_statement()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            MaxRows = 1,
            Statements =
            [
                Statement("SELECT id FROM items ORDER BY id", StatementKind.Select),
                Statement("SELECT count(*) FROM items", StatementKind.Select),
            ],
        };

        var result = await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None);

        Assert.True(result.Statements[0].Result!.Truncated);
        Assert.Equal(3L, result.Statements[1].Result!.Rows[0][0]);
    }

    [PostgreSqlFact]
    public async Task Saved_query_parameters_are_bound()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT name FROM items WHERE id = @id OR name = @name OR @id < 0", StatementKind.Select)],
            Parameters = new Dictionary<string, object?> { ["id"] = 2L, ["name"] = "x' OR '1'='1" },
        };

        var result = await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None);

        Assert.Equal("b", Assert.Single(result.Statements[0].Result!.Rows)[0]);
    }

    [PostgreSqlFact]
    public async Task The_write_preview_commits_only_when_confirmed()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            Statements = [Statement("UPDATE items SET name = 'p' WHERE id <= 2", StatementKind.Update)],
        };

        var refused = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), Password, request, (preview, _) => Task.FromResult(preview.Statements[0].AffectedRows == 0), CancellationToken.None);
        Assert.False(refused.Committed);
        Assert.Equal("a", await db.NameAsync(1));

        var confirmed = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), Password, request, (preview, _) => Task.FromResult(preview.Statements[0].AffectedRows == 2), CancellationToken.None);
        Assert.True(confirmed.Committed);
        Assert.Equal("p", await db.NameAsync(1));
    }

    [PostgreSqlFact]
    public async Task Plan_and_estimate_come_from_explain_and_run_nothing()
    {
        await using var db = await TempPgDatabase.CreateAsync();

        var plan = await Provider.ExplainAsync(
            Profile(db), Password, Statement("SELECT * FROM items WHERE id > 1", StatementKind.Select), 30, CancellationToken.None);
        var estimate = await Provider.EstimateRowsAsync(
            Profile(db), Password, Statement("DELETE FROM items WHERE id > 1", StatementKind.Delete), 30, CancellationToken.None);

        Assert.Equal("PLAN", Assert.Single(plan.Columns).Name);
        Assert.Contains(plan.Rows, row => ((string)row[0]!).Contains("items", StringComparison.Ordinal));
        Assert.NotNull(estimate);
        Assert.Equal(3, await db.CountAsync());
    }

    [PostgreSqlFact]
    public async Task Metadata_lists_describes_and_finds()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE \"Orders\" (id serial PRIMARY KEY, item_id integer REFERENCES items (id), qty numeric(10,2))");
        await db.RunAsync("CREATE INDEX orders_item ON \"Orders\" (item_id, qty)");
        var profile = Profile(db);

        var tables = await Provider.ListTablesAsync(profile, Password, null, "%", 50, CancellationToken.None);
        var items = await Provider.DescribeTableAsync(profile, Password, "ITEMS", CancellationToken.None);
        var orders = await Provider.DescribeTableAsync(profile, Password, "public.\"Orders\"", CancellationToken.None);
        var missing = await Provider.DescribeTableAsync(profile, Password, "\"Orders; DROP TABLE items\"", CancellationToken.None);
        var columns = await Provider.FindColumnsAsync(profile, Password, "%NAM%", null, 10, CancellationToken.None);

        Assert.Contains(new TableInfo("public", "items", "TABLE", null), tables);
        Assert.Contains(tables, t => t.Name == "item_names" && t.Type == "VIEW");
        Assert.Equal(["id", "name"], items!.Columns.Select(c => c.Name));
        Assert.Equal(50, items.Columns[1].Length);
        Assert.Equal("Item name", items.Columns[1].Comment);
        Assert.Equal(["id"], items.PrimaryKey);
        Assert.Equal("Orders", orders!.Name);
        Assert.Equal(10, orders.Columns[2].Precision);
        Assert.Equal(2, orders.Columns[2].Scale);
        Assert.Equal(["item_id"], Assert.Single(orders.ForeignKeys).Columns);
        Assert.Contains(orders.Indexes, i => i.Name == "orders_item" && i.Columns.SequenceEqual(["item_id", "qty"]));
        Assert.Null(missing);
        Assert.Contains(columns, c => c.Table == "items" && c.Column == "name");
        Assert.Contains(columns, c => c.Table == "item_names" && c.Column == "name");
    }

    [PostgreSqlFact]
    public async Task Source_of_views_and_functions()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var profile = Profile(db);

        var view = await Provider.GetSourceAsync(profile, Password, "item_names", CancellationToken.None);
        var function = await Provider.GetSourceAsync(profile, Password, "public.add_one", CancellationToken.None);
        var missing = await Provider.GetSourceAsync(profile, Password, "nothing_here", CancellationToken.None);

        Assert.Equal("VIEW", view!.Type);
        Assert.Contains(view.Lines, line => line.Contains("FROM items", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("FUNCTION", function!.Type);
        Assert.Contains(function.Lines, line => line.Contains("x + 1", StringComparison.Ordinal));
        Assert.Null(missing);
    }

    [PostgreSqlFact]
    public async Task Values_of_postgresql_types_are_readable()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements =
            [
                Statement(
                    "SELECT ARRAY[1, 2, NULL]::integer[], interval '1 mon 2 days 03:04:05', B'101', " +
                    "'NaN'::numeric, '1e40'::numeric, 'infinity'::timestamp, " +
                    "'{\"a\": 1}'::jsonb, '00000000-0000-0000-0000-000000000001'::uuid, '10.0.0.0/8'::cidr",
                    StatementKind.Select),
            ],
        };

        var row = (await Provider.ExecuteAsync(Profile(db), Password, request, CancellationToken.None))
            .Statements[0].Result!.Rows[0];

        Assert.Equal("{1,2,NULL}", row[0]);
        Assert.Equal("1 mon 2 days 03:04:05", row[1]);
        Assert.Equal("101", row[2]);
        Assert.All(row, value => Assert.NotNull(value));
    }

    [PostgreSqlFact]
    public async Task Reads_run_as_the_main_role_and_writes_as_the_write_role()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var roles = await PgRolePair.CreateAsync(db);
        var harness = new GatewayHarness();
        var profile = PostgreSqlServer.Profile(db.Name, roles.Reader) with
        {
            EncryptedPassword = harness.Vault.Encrypt(roles.ReaderPassword),
            WriteUsername = roles.Writer,
            EncryptedWritePassword = harness.Vault.Encrypt(roles.WriterPassword),
            IsEnabled = true,
            Permissions = PermissionSet.ReadOnly.With(SqlPermission.Insert, new PermissionRule(true, false)),
        };
        harness.Connections.Add(profile);

        var read = await harness.Gateway.RunQueryAsync(Client, "PG_TEST", "SELECT current_user AS who", null, default);
        var insert = await harness.Gateway.ExecuteSqlAsync(
            Client, "PG_TEST", "INSERT INTO items (id, name) VALUES (4, current_user)", null, default);
        var refused = await harness.Gateway.RunQueryAsync(
            Client, "PG_TEST", "SELECT set_config('role', 'postgres', false)", null, default);
        var reader = await Provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForReads(profile), roles.ReaderPassword, CancellationToken.None);
        var writer = await Provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForWrites(profile), roles.WriterPassword, CancellationToken.None);

        Assert.True(read.IsSuccess, read.Message);
        Assert.Equal(roles.Reader, read.Value!.Rows[0][0]);
        Assert.True(insert.IsSuccess, insert.Message);
        Assert.Equal(roles.Writer, await db.NameAsync(4));
        Assert.False(refused.IsSuccess);
        Assert.False(reader.CanWrite);
        Assert.True(writer.CanWrite);
        Assert.Contains(writer.Findings, f => f.Contains("INSERT", StringComparison.Ordinal));
    }

    /// <summary>The real gateway, analyzer and PostgreSQL provider, with in-memory storage.</summary>
    private sealed class GatewayHarness
    {
        public GatewayHarness()
        {
            Gateway = new QueryGateway(
                Vault,
                new GatewayControl(),
                Connections,
                new SqlAnalyzer(),
                new PostgreSqlOnly(),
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

    private sealed class PostgreSqlOnly : IDatabaseProviderFactory
    {
        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.PostgreSql];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.PostgreSql ? Provider : throw new NotSupportedException();
    }
}
