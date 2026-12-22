using Doorman.Core;
using Npgsql;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// The transaction kept open between requests on a real PostgreSQL. Its particularity: any error aborts the whole transaction
/// until a savepoint is restored, and DDL is part of it like anything else.
/// </summary>
public sealed class PostgreSqlManualTransactionTests
{
    private const string AllItems = "SELECT id, name FROM items ORDER BY id";

    private static Task<IDatabaseTransaction> BeginAsync(TempPgDatabase db) =>
        new PostgreSqlProvider().BeginTransactionAsync(PostgreSqlServer.Profile(db.Name), PostgreSqlServer.AdminPassword, default);

    private static ExecutionRequest Request(params (StatementKind Kind, string Text)[] statements) => new()
    {
        Statements = statements.Select(statement => new SqlStatement { Kind = statement.Kind, Text = statement.Text }).ToArray(),
        MaxAffectedRows = int.MaxValue,
        TimeoutSeconds = 60,
    };

    private static ExecutionRequest Rename(int id, string name) =>
        Request((StatementKind.Update, $"UPDATE items SET name = '{name}' WHERE id = {id}"));

    private static async Task<object?> ValueInside(IDatabaseTransaction transaction, string sql)
    {
        var run = await transaction.ExecuteAsync(Request((StatementKind.Select, sql)) with { ReadOnly = true }, null, default);
        return run.Result.Statements[0].Result!.Rows[0][0];
    }

    private static async Task<string?> NameInside(IDatabaseTransaction transaction, int id) =>
        (string?)await ValueInside(transaction, $"SELECT name FROM items WHERE id = {id}");

    [PostgreSqlFact]
    public async Task Requests_see_what_is_pending_and_only_a_commit_keeps_it()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);

        var run = await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        Assert.False(run.Result.Committed);
        Assert.Equal("x", await NameInside(transaction, 1));
        await transaction.ExecuteAsync(Rename(2, "y"), null, default);

        // Another connection reads the last committed version, without waiting.
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync(AllItems));
        await transaction.CommitAsync();

        Assert.False(transaction.IsOpen);
        Assert.Equal(["1|x", "2|y", "3|c"], await db.RowsAsync(AllItems));
    }

    [PostgreSqlFact]
    public async Task Rollback_and_dispose_undo_everything()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var rolledBack = await BeginAsync(db);
        await rolledBack.ExecuteAsync(Rename(1, "x"), null, default);
        await rolledBack.RollbackAsync();
        Assert.False(rolledBack.IsOpen);
        Assert.Equal("a", await db.NameAsync(1));

        var disposed = await BeginAsync(db);
        await disposed.ExecuteAsync(Rename(1, "x"), null, default);
        await disposed.DisposeAsync();
        Assert.Equal("a", await db.NameAsync(1));
    }

    [PostgreSqlFact]
    public async Task An_error_undoes_its_request_only_and_the_transaction_goes_on()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAsync<PostgresException>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2"),
                (StatementKind.Insert, "INSERT INTO items VALUES (1, 'dup')")),
            null,
            default));

        // Without the savepoint, this read would fail with 25P02 (the transaction is aborted).
        Assert.True(transaction.IsOpen);
        Assert.Equal("x", await NameInside(transaction, 1));
        Assert.Equal("b", await NameInside(transaction, 2));

        // A second error after it: every request has a savepoint of its own.
        await Assert.ThrowsAsync<PostgresException>(() => transaction.ExecuteAsync(
            Request((StatementKind.Select, "SELECT 1 / 0")), null, default));
        await transaction.ExecuteAsync(Rename(3, "z"), null, default);
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|z"], await db.RowsAsync(AllItems));
    }

    [PostgreSqlFact]
    public async Task A_refused_result_undoes_its_request_only()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        var refused = await transaction.ExecuteAsync(Rename(2, "y"), _ => false, default);

        Assert.False(refused.Accepted);
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync(AllItems));
    }

    [PostgreSqlFact]
    public async Task A_cancel_undoes_its_request_and_keeps_the_transaction()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));

        await Assert.ThrowsAnyAsync<Exception>(() => transaction.ExecuteAsync(
            Request((StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2"), (StatementKind.Select, "SELECT pg_sleep(60)")), null, cts.Token));

        Assert.True(transaction.IsOpen);
        Assert.Equal("b", await NameInside(transaction, 2));
        await transaction.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync(AllItems));
    }

    [PostgreSqlFact]
    public async Task Ddl_is_part_of_the_transaction()
    {
        const string exists = "SELECT count(*) FROM pg_catalog.pg_tables WHERE tablename = 'novos'";
        Assert.False(new PostgreSqlProvider().DdlCommits);
        await using var db = await TempPgDatabase.CreateAsync();

        await using (var undone = await BeginAsync(db))
        {
            await undone.ExecuteAsync(Rename(1, "x"), null, default);
            await undone.ExecuteAsync(Request((StatementKind.Ddl, "CREATE TABLE novos (id integer)")), null, default);
            await undone.ExecuteAsync(Request((StatementKind.Insert, "INSERT INTO novos VALUES (7)")), null, default);
            Assert.Equal(7L, Convert.ToInt64(await ValueInside(undone, "SELECT id FROM novos")));
            Assert.Equal(["0"], await db.RowsAsync(exists));
            await undone.RollbackAsync();
        }

        Assert.Equal(["0"], await db.RowsAsync(exists));
        Assert.Equal("a", await db.NameAsync(1));

        await using var kept = await BeginAsync(db);
        await kept.ExecuteAsync(Request((StatementKind.Ddl, "CREATE TABLE novos (id integer)")), null, default);
        await Assert.ThrowsAsync<PostgresException>(() => kept.ExecuteAsync(
            Request((StatementKind.Ddl, "CREATE TABLE novos (id integer)")), null, default));
        await kept.CommitAsync();
        Assert.Equal(["1"], await db.RowsAsync(exists));
    }

    [PostgreSqlFact]
    public async Task A_killed_connection_ends_the_transaction_without_a_commit()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        var backend = await ValueInside(transaction, "SELECT pg_backend_pid()");
        await db.RunAsync($"SELECT pg_terminate_backend({backend})");
        await Task.Delay(500);

        await Assert.ThrowsAnyAsync<Exception>(() => transaction.ExecuteAsync(Rename(2, "y"), null, default));

        Assert.False(transaction.IsOpen);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync(AllItems));
    }
}
