namespace Doorman.Gateway.Tests;

using System.Data.Common;
using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>Steps 12 to 15: approval, execution, limits, masking, error mapping, cancellation and history.</summary>
public sealed class ExecutionTests
{
    private const string UpdateSql = "UPDATE T SET A = 1";
    private const string ReadSql = "SELECT * FROM T";

    [Fact]
    public async Task Wallet_connection_runs_with_a_null_password_and_never_touches_the_vault()
    {
        var fx = new GatewayFixture();
        // Even a stale encrypted password must be ignored.
        var stale = fx.Vault.Encrypt("stale");
        fx.AddConnection(GatewayFixture.NewProfile(encryptedPassword: stale, useWallet: true));
        fx.Analyzer.Register(ReadSql, Analyses.Of(Analyses.Statement(StatementKind.Select, ReadSql, objects: "T")));
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Select }],
        };
        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, fx.Vault.DecryptCalls);
        Assert.Null(Assert.Single(fx.Provider.Passwords));
    }

    [Fact]
    public async Task Permission_without_approval_executes_in_a_write_transaction()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions((SqlPermission.Update, false)),
            encryptedPassword: fx.Vault.Encrypt("secret")));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        fx.Provider.Result = new ExecutionResult
        {
            Committed = true,
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 3 }],
        };

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Committed);
        var request = Assert.Single(fx.Provider.Requests);
        Assert.False(request.ReadOnly);
        Assert.Equal("secret", fx.Provider.Passwords[0]);
        Assert.Empty(fx.Approvals.Pending);

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal("execute_sql", entry.Tool);
        Assert.Equal("Update", entry.Operations);
        Assert.Equal(3, entry.AffectedRows);
    }

    [Fact]
    public async Task Pure_reads_run_read_only_through_either_tool()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.All(fx.Provider.Requests, request => Assert.True(request.ReadOnly));
    }

    [Fact]
    public async Task Execute_sql_with_writes_is_not_read_only()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, false))));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
    }

    [Fact]
    public async Task Approval_approved_executes()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, true))));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        var request = await requested;

        Assert.Equal(UpdateSql, request.Sql);
        Assert.Equal("VENDAS_DEV", request.ConnectionName);
        Assert.Equal(GatewayFixture.Start.AddSeconds(120), request.ExpiresAt);
        Assert.True(fx.Approvals.Resolve(request.Id, approved: true));

        var result = await pending;
        Assert.True(result.IsSuccess);
        Assert.Single(fx.Provider.Requests);
        Assert.Empty(fx.Approvals.Pending);
    }

    [Fact]
    public async Task Approval_denied_is_reported_as_denied_and_does_not_execute()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, true))));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: false);

        var result = await pending;
        Assert.Equal(RequestOutcome.Denied, result.Outcome);
        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
        Assert.Empty(fx.Provider.Requests);
        Assert.Equal(BlockReason.ApprovalDenied, Assert.Single(fx.History.Entries).Reason);
    }

    [Fact]
    public async Task Approval_that_times_out_is_reported_as_expired()
    {
        var fx = new GatewayFixture();
        fx.Settings.Current = new AppSettings { ApprovalTimeoutSeconds = 120 };
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, true))));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        await requested;
        fx.Time.Advance(TimeSpan.FromSeconds(121));

        var result = await pending;
        Assert.Equal(RequestOutcome.Denied, result.Outcome);
        Assert.Equal(BlockReason.ApprovalExpired, result.Reason);
        Assert.Empty(fx.Provider.Requests);
        Assert.Empty(fx.Approvals.Pending);
    }

    [Fact]
    public async Task Require_approval_for_reads_asks_for_a_plain_read()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { RequireApprovalForReads = true });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        var request = await requested;
        Assert.Contains(StatementKind.Select, request.Operations);
        fx.Approvals.Resolve(request.Id, approved: true);

        Assert.True((await pending).IsSuccess);
    }

    [Theory]
    [InlineData(null, 500)]
    [InlineData(10000, 500)]
    [InlineData(50, 50)]
    [InlineData(0, 1)]
    public async Task Max_rows_is_the_smaller_of_request_and_connection_rule(int? requested, int expected)
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { MaxRows = 500 });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, requested, default);

        Assert.Equal(expected, Assert.Single(fx.Provider.Requests).MaxRows);
    }

    [Fact]
    public async Task Execution_passes_timeout_and_affected_row_limits_from_the_rules()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { TimeoutSeconds = 12, MaxAffectedRows = 7 });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        var request = Assert.Single(fx.Provider.Requests);
        Assert.Equal(12, request.TimeoutSeconds);
        Assert.Equal(7, request.MaxAffectedRows);
    }

    [Fact]
    public async Task Masked_columns_are_replaced_and_listed_without_touching_the_provider_rows()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        var providerRows = new object?[][] { new object?[] { 1L, "123.456", "Ana", "x" }, new object?[] { 2L, null, "Bia", "y" } };
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult
            {
                Index = 0,
                Kind = StatementKind.Select,
                Result = new QueryResult
                {
                    Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("CPF", "VARCHAR2"), new ColumnInfo("NOME", "VARCHAR2"), new ColumnInfo("STATUS", "VARCHAR2")],
                    Rows = providerRows,
                },
            }],
        };

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.True(result.IsSuccess);
        var value = result.Value!;
        Assert.Equal(new[] { "CPF", "NOME" }, value.MaskedColumns);
        Assert.Equal(new object?[] { 1L, "***", "***", "x" }, value.Rows[0]);
        Assert.Equal(new object?[] { 2L, null, "***", "y" }, value.Rows[1]);
        Assert.Equal("123.456", providerRows[0][1]);
        Assert.Equal("Ana", providerRows[0][2]);
    }

    [Fact]
    public async Task Affected_rows_limit_exceeded_is_blocked_with_the_numbers()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Delete, false))));
        const string sql = "DELETE FROM T";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Delete, sql, objects: "T")));
        fx.Provider.OnExecute = (_, _) => throw new AffectedRowsLimitExceededException(100, 250);

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.AffectedRowsLimitExceeded, result.Reason);
        Assert.Contains("250", result.Message);
        Assert.Contains("100", result.Message);
    }

    [Fact]
    public async Task Database_error_is_failed_with_the_database_message_and_an_encrypted_copy_in_history()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Provider.OnExecute = (_, _) => throw new FakeDbException("ORA-00942: table or view does not exist");

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.Equal(RequestOutcome.Failed, result.Outcome);
        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Contains("ORA-00942", result.Message);

        var entry = Assert.Single(fx.History.Entries);
        Assert.NotNull(entry.EncryptedError);
        Assert.Equal("ORA-00942: table or view does not exist", fx.Vault.Decrypt(entry.EncryptedError!));
    }

    [Fact]
    public async Task Timeout_is_reported_as_failed_timeout()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { TimeoutSeconds = 0 });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Provider.OnExecute = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ExecutionResult();
        };

        var running = fx.WaitForRunning();
        var pending = fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        await running;

        // 0 s timeout + 5 s grace.
        fx.Time.Advance(TimeSpan.FromSeconds(6));
        var result = await pending;

        Assert.Equal(RequestOutcome.Failed, result.Outcome);
        Assert.Equal(BlockReason.Timeout, result.Reason);
    }

    [Fact]
    public async Task Cancel_from_the_activity_monitor_is_cancelled_by_user()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Provider.OnExecute = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ExecutionResult();
        };
        var started = new TaskCompletionSource<RunningQuery>(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Activity.Changed += (_, _) =>
        {
            var running = fx.Activity.Running;
            if (running.Count == 1)
            {
                started.TrySetResult(running[0]);
            }
        };

        var pending = fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        var query = await started.Task;

        Assert.True(fx.Activity.Cancel(query.Id));
        Assert.False(fx.Activity.Cancel(query.Id));

        var result = await pending;
        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Equal(BlockReason.CancelledByUser, result.Reason);
        Assert.Empty(fx.Activity.Running);
    }

    [Fact]
    public async Task Caller_cancellation_during_execution_is_cancelled_by_user()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        using var cts = new CancellationTokenSource();
        fx.Provider.OnExecute = async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return new ExecutionResult();
        };

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, cts.Token);

        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Equal(BlockReason.CancelledByUser, result.Reason);
    }

    [Fact]
    public async Task Token_cancelled_before_any_work_throws()
    {
        var fx = new GatewayFixture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, cts.Token));
        Assert.Empty(fx.History.Entries);
    }

    [Fact]
    public async Task Connection_is_touched_after_execution()
    {
        var fx = new GatewayFixture();
        var profile = fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        var touch = Assert.Single(fx.Connections.Touches);
        Assert.Equal(profile.Id, touch.Id);
        Assert.Equal(GatewayFixture.Start, touch.When);
    }

    [Fact]
    public async Task Every_call_writes_one_history_entry_including_blocked_ones()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        var client = GatewayFixture.NewClient("Cursor");

        await fx.Gateway.ListConnectionsAsync(client, default);
        await fx.Gateway.ListTablesAsync(client, "VENDAS_DEV", null, null, default);
        await fx.Gateway.DescribeTableAsync(client, "VENDAS_DEV", "T", default);
        await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", ReadSql, null, default);
        await fx.Gateway.ExecuteSqlAsync(client, "missing", ReadSql, null, default);

        Assert.Equal(
            new[] { "list_connections", "list_tables", "describe_table", "run_query", "execute_sql" },
            fx.History.Entries.Select(entry => entry.Tool));
        Assert.All(fx.History.Entries, entry => Assert.Equal("Cursor", entry.ClientName));

        var unknown = fx.History.Entries[4];
        Assert.Equal(BlockReason.UnknownConnection, unknown.Reason);
        Assert.Null(unknown.ConnectionName);
        Assert.Equal(ReadSql, fx.Vault.Decrypt(unknown.EncryptedSql!));
    }

    [Fact]
    public async Task Locked_vault_writes_history_without_encrypted_sql()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Vault.State = VaultState.Locked;

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.Equal(BlockReason.VaultLocked, result.Reason);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Null(entry.EncryptedSql);
        Assert.Null(entry.EncryptedError);
        Assert.Equal(BlockReason.VaultLocked, entry.Reason);
    }

    [Fact]
    public async Task Run_query_rows_are_counted_in_history()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult
            {
                Index = 0,
                Kind = StatementKind.Select,
                Result = new QueryResult { Columns = [new ColumnInfo("A", "NUMBER")], Rows = [[1L], [2L]] },
            }],
        };

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.Equal(2, result.Value!.Rows.Count);
        Assert.Equal(2, Assert.Single(fx.History.Entries).RowCount);
    }

    [Fact]
    public async Task Execute_sql_masks_each_result_set_and_sums_affected_rows()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions(
            (SqlPermission.Update, false),
            (SqlPermission.MultipleStatements, false))));
        const string sql = "UPDATE T SET A = 1; SELECT CPF FROM T";
        fx.Analyzer.Register(sql, Analyses.Of(
            Analyses.Statement(StatementKind.Update, "UPDATE T SET A = 1", objects: "T"),
            Analyses.Statement(StatementKind.Select, "SELECT CPF FROM T", objects: "T")));
        fx.Provider.Result = new ExecutionResult
        {
            Committed = true,
            Statements =
            [
                new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 4 },
                new StatementResult
                {
                    Index = 1,
                    Kind = StatementKind.Select,
                    Result = new QueryResult { Columns = [new ColumnInfo("CPF", "VARCHAR2")], Rows = [["111"]] },
                },
            ],
        };

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal("***", result.Value!.Statements[1].Result!.Rows[0][0]);
        Assert.Equal(new[] { "CPF" }, result.Value.Statements[1].Result!.MaskedColumns);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(4, entry.AffectedRows);
        Assert.Equal(1, entry.RowCount);
        Assert.Equal("Update,Select", entry.Operations);
    }

    private sealed class FakeDbException(string message) : DbException(message);
}
