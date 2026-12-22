using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Doorman.Core;

namespace Doorman.Providers.Tests;

/// <summary>
/// What a manual transaction sends to Oracle and PostgreSQL, and what it concludes from the answers, on a scripted connection
/// (the SQL Server side runs on a real server in the integration tests).
/// </summary>
public sealed partial class ManualTransactionTests
{
    private const string Save = "SAVEPOINT doorman_run";
    private const string Restore = "ROLLBACK TO SAVEPOINT doorman_run";
    private const string Release = "RELEASE SAVEPOINT doorman_run";
    private const string OracleId = "SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID FROM DUAL";
    private const string OracleState = "SELECT 1 FROM DUAL";

    private static async Task<ManualTransaction> BeginAsync(IDatabaseProvider provider, ScriptedConnection connection) =>
        await ManualTransaction.BeginAsync(
            connection, Static<ExecutionDialect>(provider, "Dialect"), Static<TransactionDialect>(provider, "Transactions"), default);

    private static T Static<T>(IDatabaseProvider provider, string field) =>
        (T)provider.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static ExecutionRequest Request(string text, StatementKind kind = StatementKind.Update) => new()
    {
        Statements = [new SqlStatement { Text = text, Kind = kind }],
        MaxAffectedRows = int.MaxValue,
        ReadOnly = true,
    };

    [Fact]
    public async Task PostgreSql_marks_runs_and_releases_and_never_turns_read_only()
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);

        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);
        await transaction.CommitAsync();

        Assert.Equal(["begin", Save, "UPDATE a", "SELECT 1", Release, "commit", "close"], connection.Log);
    }

    [Theory]
    [InlineData("SELECT pkg.f(1) FROM DUAL", true)]
    [InlineData("-- c\r\n /* SELECT */ with x AS (SELECT pkg.f(1) v FROM DUAL) SELECT v FROM x", true)]
    [InlineData("CALL pkg.p(1)", false)]
    [InlineData("/* SELECT", false)]
    public async Task Oracle_select_that_calls_code_returns_its_rows(string text, bool rows)
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new OracleProvider(), connection);

        var result = await transaction.ExecuteAsync(Request(text, StatementKind.Execute), null, default);

        Assert.Equal(rows, Assert.Single(result.Result.Statements).Result is not null);
        Assert.Contains(text, connection.Log);
    }

    [Fact]
    public async Task PostgreSql_recovers_from_the_aborted_state_by_restoring_the_savepoint()
    {
        var connection = new ScriptedConnection { AbortsOnError = true };
        connection.Fail("bad");
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);
        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);
        connection.Log.Clear();

        var error = await Assert.ThrowsAsync<ScriptedException>(() => transaction.ExecuteAsync(Request("bad"), null, default));

        Assert.Equal("bad", error.Message);
        Assert.Equal([Save, "bad", "SELECT 1", Restore, Release], connection.Log);
        Assert.True(transaction.IsOpen);
        await transaction.CommitAsync();
        Assert.Contains("commit", connection.Log);
    }

    [Fact]
    public async Task When_the_savepoint_cannot_be_restored_everything_is_rolled_back_and_no_commit_is_possible()
    {
        var connection = new ScriptedConnection { AbortsOnError = true };
        connection.Fail("bad", Restore);
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);

        await Assert.ThrowsAsync<ScriptedException>(() => transaction.ExecuteAsync(Request("bad"), null, default));

        Assert.False(transaction.IsOpen);
        Assert.Equal(["rollback", "close"], connection.Log.TakeLast(2));
        await Assert.ThrowsAsync<InvalidOperationException>(transaction.CommitAsync);
        Assert.DoesNotContain("commit", connection.Log);
    }

    [Fact]
    public async Task Oracle_restores_the_savepoint_after_an_error()
    {
        var connection = new ScriptedConnection { TransactionId = () => "1.2.3" };
        connection.Fail("bad");
        await using var transaction = await BeginAsync(new OracleProvider(), connection);

        await Assert.ThrowsAsync<ScriptedException>(() => transaction.ExecuteAsync(Request("bad"), null, default));

        Assert.True(transaction.IsOpen);
        Assert.Equal(["begin", OracleId, Save, "bad", OracleState, OracleId, Restore], connection.Log);
    }

    [Fact]
    public async Task Oracle_notices_code_that_commits_by_the_transaction_id()
    {
        string? id = null;
        var connection = new ScriptedConnection { TransactionId = () => id };
        await using var transaction = await BeginAsync(new OracleProvider(), connection);

        connection.OnRun = _ => id = "1.1.1";
        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);
        Assert.False(transaction.WasRestarted);

        // Committed inside, then changed something else.
        connection.OnRun = _ => id = "2.2.2";
        await transaction.ExecuteAsync(Request("BEGIN p; END;", StatementKind.ProceduralBlock), null, default);
        Assert.True(transaction.WasRestarted);
        Assert.True(transaction.IsOpen);

        // Committed inside and nothing after it.
        connection.OnRun = _ => id = null;
        await transaction.ExecuteAsync(Request("BEGIN p; END;", StatementKind.ProceduralBlock), null, default);
        Assert.False(transaction.IsOpen);
    }

    [Fact]
    public async Task A_refused_result_restores_the_savepoint()
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);

        var run = await transaction.ExecuteAsync(Request("UPDATE a"), _ => false, default);

        Assert.False(run.Accepted);
        Assert.True(transaction.IsOpen);
        Assert.Equal([Restore, Release], connection.Log.TakeLast(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_fails_says_whether_the_server_refused_it(bool stillAnswers)
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);
        connection.Fail("commit");
        if (!stillAnswers)
        {
            connection.Fail("SELECT 1");
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(transaction.CommitAsync);

        Assert.Equal(stillAnswers, error is ScriptedException);
        Assert.Equal(!stillAnswers, error is CommitOutcomeUnknownException);
        Assert.False(transaction.IsOpen);
        Assert.Equal("close", connection.Log[^1]);
    }

    [Fact]
    public async Task A_cancel_before_the_run_costs_nothing()
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new PostgreSqlProvider(), connection);
        connection.Log.Clear();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transaction.ExecuteAsync(Request("UPDATE a"), null, new CancellationToken(canceled: true)));

        Assert.Empty(connection.Log);
        Assert.True(transaction.IsOpen);
    }

    [Fact]
    public void Only_oracle_commits_on_ddl()
    {
        Assert.True(new OracleProvider().DdlCommits);
        Assert.False(new SqlServerProvider().DdlCommits);
        Assert.False(new PostgreSqlProvider().DdlCommits);
    }

    private sealed class ScriptedException(string text) : DbException(text);

    /// <summary>Records every command and fails the ones it was told to.</summary>
    private sealed class ScriptedConnection : DbConnection
    {
        private readonly HashSet<string> _failing = new(StringComparer.Ordinal);
        private bool _aborted;

        public List<string> Log { get; } = [];

        /// <summary>Like PostgreSQL: after an error only the restore is accepted.</summary>
        public bool AbortsOnError { get; init; }

        public Func<string?> TransactionId { get; init; } = () => null;

        /// <summary>Called when a statement of a request (not one of the transaction's own) runs.</summary>
        public Action<string>? OnRun { get; set; }

        /// <summary>The rows a query returns; none by default.</summary>
        public Func<string, DataTable> Rows { get; init; } = _ => new DataTable();

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Open;

        public void Fail(params string[] texts) => _failing.UnionWith(texts);

        public object? Run(string text)
        {
            Log.Add(text);
            if (_aborted && text != Restore && text != "rollback")
            {
                throw new ScriptedException("aborted");
            }

            if (_failing.Contains(text))
            {
                _aborted = AbortsOnError;
                throw new ScriptedException(text);
            }

            _aborted = false;
            if (text == OracleId)
            {
                return TransactionId() ?? (object)DBNull.Value;
            }

            if (!text.StartsWith("SELECT 1", StringComparison.Ordinal) && !text.Contains("SAVEPOINT", StringComparison.Ordinal))
            {
                OnRun?.Invoke(text);
            }

            return 1;
        }

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Open()
        {
        }

        public override void Close()
        {
        }

        protected override void Dispose(bool disposing) => Log.Add("close");

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            Log.Add("begin");
            return new ScriptedTransaction(this);
        }

        protected override DbCommand CreateDbCommand() => new ScriptedCommand(this);
    }

    private sealed class ScriptedTransaction(ScriptedConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => connection.Run("commit");

        public override void Rollback() => connection.Run("rollback");
    }

    private sealed class ScriptedCommand(ScriptedConnection connection) : DbCommand
    {
        /// <summary>Only a place to keep the parameters.</summary>
        private readonly Microsoft.Data.SqlClient.SqlCommand _holder = new();

        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => _holder.Parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery()
        {
            connection.Run(CommandText);
            return 1;
        }

        public override object? ExecuteScalar() => connection.Run(CommandText);

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => _holder.CreateParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            connection.Run(CommandText);
            return connection.Rows(CommandText).CreateDataReader();
        }
    }
}
