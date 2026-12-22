using Doorman.Core;
using Microsoft.Data.SqlClient;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// The transaction kept open between requests on a real SQL Server: what each request sees, and what is left of it after
/// errors, cancels, procedures that end transactions and a killed connection.
/// </summary>
public sealed class SqlServerManualTransactionLocalDbTests
{
    private const string LongRead =
        "SELECT SUM(CAST(CHECKSUM(a.object_id, b.object_id, c.object_id) AS BIGINT)) AS N " +
        "FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c";

    private static ConnectionProfile Profile(TempDatabase db) => new()
    {
        Name = "LOCALDB_TX",
        Kind = DatabaseKind.SqlServer,
        DataSource = LocalDb.Instance,
        Database = db.Name,
        UseWindowsAuthentication = true,
    };

    private static Task<IDatabaseTransaction> BeginAsync(TempDatabase db) =>
        new SqlServerProvider().BeginTransactionAsync(Profile(db), null, default);

    private static ExecutionRequest Request(params (StatementKind Kind, string Text)[] statements) => new()
    {
        Statements = statements.Select(statement => new SqlStatement { Kind = statement.Kind, Text = statement.Text }).ToArray(),
        MaxAffectedRows = int.MaxValue,
        TimeoutSeconds = 60,
    };

    private static ExecutionRequest Rename(int id, string name) =>
        Request((StatementKind.Update, $"UPDATE ITEMS SET NAME = N'{name}' WHERE ID = {id}"));

    private static async Task<string?> NameInside(IDatabaseTransaction transaction, int id)
    {
        var run = await transaction.ExecuteAsync(
            Request((StatementKind.Select, $"SELECT NAME FROM ITEMS WHERE ID = {id}")) with { ReadOnly = true }, null, default);
        return (string?)run.Result.Statements[0].Result!.Rows[0][0];
    }

    [LocalDbFact]
    public async Task Requests_see_what_is_pending_and_only_a_commit_keeps_it()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);

        var run = await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        Assert.False(run.Result.Committed);
        Assert.Equal("x", await NameInside(transaction, 1));
        await transaction.ExecuteAsync(Rename(2, "y"), null, default);
        Assert.False(await db.TryUpdateRowOneAsync("other"));
        await transaction.CommitAsync();

        Assert.False(transaction.IsOpen);
        Assert.Equal(["1|x", "2|y", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task Rollback_and_dispose_undo_everything()
    {
        await using var db = await TempDatabase.CreateAsync();
        var rolledBack = await BeginAsync(db);
        await rolledBack.ExecuteAsync(Rename(1, "x"), null, default);
        await rolledBack.RollbackAsync();
        Assert.Equal("a", await db.NameAsync(1));

        var disposed = await BeginAsync(db);
        await disposed.ExecuteAsync(Request((StatementKind.Ddl, "CREATE TABLE T2 (A INT)")), null, default);
        await disposed.DisposeAsync();

        Assert.Equal(["0"], await db.RowsAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'T2'"));
        Assert.True(await db.TryUpdateRowOneAsync("free"));
    }

    [LocalDbFact]
    public async Task An_error_undoes_its_request_only()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAsync<SqlException>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.Update, "UPDATE ITEMS SET NAME = N'y' WHERE ID = 2"),
                (StatementKind.Insert, "INSERT INTO ITEMS VALUES (1, N'dup')")),
            null,
            default));

        Assert.True(transaction.IsOpen);
        Assert.Equal("x", await NameInside(transaction, 1));
        Assert.Equal("b", await NameInside(transaction, 2));
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_refused_result_undoes_its_request_only()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        var refused = await transaction.ExecuteAsync(Rename(2, "y"), _ => false, default);

        Assert.False(refused.Accepted);
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_cancel_undoes_its_request_and_keeps_the_transaction()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));

        await Assert.ThrowsAnyAsync<Exception>(() => transaction.ExecuteAsync(
            Request((StatementKind.Update, "UPDATE ITEMS SET NAME = N'y' WHERE ID = 2"), (StatementKind.Select, LongRead)), null, cts.Token));

        Assert.True(transaction.IsOpen);
        Assert.Equal("b", await NameInside(transaction, 2));
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_read_cut_at_the_row_limit_keeps_the_transaction()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        var read = await transaction.ExecuteAsync(
            Request((StatementKind.Select, "SELECT a.object_id FROM sys.all_objects a CROSS JOIN sys.all_objects b")) with { MaxRows = 5 }, null, default);

        Assert.True(read.Result.Statements[0].Result!.Truncated);
        Assert.True(transaction.IsOpen);
        await transaction.CommitAsync();
        Assert.Equal("x", await db.NameAsync(1));
    }

    [LocalDbTheory]
    [InlineData("ROLLBACK", "a")]
    [InlineData("COMMIT", "x")]
    public async Task Code_that_ends_the_transaction_stops_the_request_before_anything_runs_outside_it(string ending, string first)
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        // Sent on, the UPDATE would commit by itself.
        await Assert.ThrowsAnyAsync<Exception>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.ProceduralBlock, $"DECLARE @n INT = 1; IF @n = 1 {ending} TRANSACTION"),
                (StatementKind.Update, "UPDATE ITEMS SET NAME = N'y' WHERE ID = 2")),
            null,
            default));

        Assert.False(transaction.IsOpen);
        Assert.Equal([$"1|{first}", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_last_statement_that_ends_the_transaction_is_noticed()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await transaction.ExecuteAsync(Request((StatementKind.ProceduralBlock, "BEGIN ROLLBACK TRANSACTION END")), null, default);

        Assert.False(transaction.IsOpen);
    }

    [LocalDbFact]
    public async Task A_doomed_transaction_is_over_even_when_the_code_swallows_the_error()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        // Error 3998: SQL Server rolls a doomed transaction back at the end of the batch.
        await Assert.ThrowsAsync<SqlException>(() => transaction.ExecuteAsync(
            Request((StatementKind.ProceduralBlock,
                "BEGIN SET XACT_ABORT ON; BEGIN TRY INSERT INTO ITEMS VALUES (1, N'dup') END TRY BEGIN CATCH PRINT 'caught' END CATCH END")),
            null,
            default));

        Assert.False(transaction.IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.CommitAsync());
        await transaction.RollbackAsync();
        Assert.Equal("a", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Xact_abort_in_the_code_that_fails_never_leaves_part_of_it()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAsync<SqlException>(() => transaction.ExecuteAsync(
            Request((StatementKind.ProceduralBlock, "BEGIN SET XACT_ABORT ON; UPDATE ITEMS SET NAME = N'y' WHERE ID = 2; INSERT INTO ITEMS VALUES (1, N'dup') END")),
            null,
            default));

        Assert.False(transaction.IsOpen);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_procedure_that_forgets_its_commit_does_not_swallow_ours()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE FORGETFUL AS BEGIN TRANSACTION; UPDATE ITEMS SET NAME = N'y' WHERE ID = 2");
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        // Error 266 (transaction count mismatch): the request is undone, but @@TRANCOUNT stays at 2.
        await Assert.ThrowsAsync<SqlException>(() => transaction.ExecuteAsync(
            Request((StatementKind.Execute, "EXEC FORGETFUL")), null, default));
        Assert.True(transaction.IsOpen);
        await transaction.CommitAsync();

        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
        Assert.True(await db.TryUpdateRowOneAsync("free"));
    }

    [LocalDbFact]
    public async Task A_killed_connection_ends_the_transaction_without_a_commit()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var running = await BeginAsync(db);
        await running.ExecuteAsync(Rename(1, "x"), null, default);
        await KillAsync(db, running);
        await Assert.ThrowsAnyAsync<Exception>(() => running.ExecuteAsync(Rename(2, "y"), null, default));
        Assert.False(running.IsOpen);

        await using var committing = await BeginAsync(db);
        await committing.ExecuteAsync(Rename(1, "x"), null, default);
        await KillAsync(db, committing);
        await Assert.ThrowsAnyAsync<Exception>(() => committing.CommitAsync());
        Assert.False(committing.IsOpen);

        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    private static async Task KillAsync(TempDatabase db, IDatabaseTransaction transaction)
    {
        var run = await transaction.ExecuteAsync(Request((StatementKind.Select, "SELECT CAST(@@SPID AS INT)")), null, default);
        await db.RunAsync($"KILL {run.Result.Statements[0].Result!.Rows[0][0]}");
        await Task.Delay(500);
    }
}
