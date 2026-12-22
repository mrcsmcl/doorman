using System.Data.Common;
using System.Globalization;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// The transaction kept open between requests on a real MySQL or MariaDB: what each request sees, and what is left of it after
/// errors, deadlocks, lock waits, cancels, procedures that commit and a killed connection.
/// </summary>
public sealed class MySqlManualTransactionTests
{
    private const string AllRows = "SELECT GROUP_CONCAT(id, '|', name ORDER BY id) FROM items";

    private static Task<IDatabaseTransaction> BeginAsync(TempMySqlDatabase db) =>
        new MySqlProvider().BeginTransactionAsync(MySqlServer.Profile(db.Name), MySqlServer.Admin.Password, default);

    private static ExecutionRequest Request(params (StatementKind Kind, string Text)[] statements) => new()
    {
        Statements = statements.Select(statement => new SqlStatement
        {
            Kind = statement.Kind,
            Text = statement.Text,
            ReferencedObjects = statement.Kind is StatementKind.Insert or StatementKind.Update ? ["items"] : [],
        }).ToArray(),
        MaxAffectedRows = int.MaxValue,
        TimeoutSeconds = 60,
    };

    private static ExecutionRequest Rename(int id, string name) =>
        Request((StatementKind.Update, $"UPDATE items SET name = '{name}' WHERE id = {id}"));

    private static ExecutionRequest Call(string procedure) => Request((StatementKind.Execute, $"CALL {procedure}()"));

    private static async Task<object?> ScalarInside(IDatabaseTransaction transaction, string sql)
    {
        var run = await transaction.ExecuteAsync(Request((StatementKind.Select, sql)) with { ReadOnly = true }, null, default);
        return run.Result.Statements[0].Result!.Rows[0][0];
    }

    [MySqlFact]
    public async Task Requests_see_what_is_pending_others_do_not_and_only_a_commit_keeps_it()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);

        var run = await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        await transaction.ExecuteAsync(Rename(2, "y"), null, default);

        Assert.False(run.Result.Committed);
        Assert.Equal("1|x,2|y,3|c", await ScalarInside(transaction, AllRows));
        Assert.Equal("1|a,2|b,3|c", await db.ScalarAsync(AllRows));
        await transaction.CommitAsync();
        Assert.False(transaction.IsOpen);
        Assert.Equal("1|x,2|y,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task Rollback_and_dispose_undo_everything()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var rolledBack = await BeginAsync(db);
        await rolledBack.ExecuteAsync(Rename(1, "x"), null, default);
        await rolledBack.RollbackAsync();

        var disposed = await BeginAsync(db);
        await disposed.ExecuteAsync(Rename(2, "y"), null, default);
        await disposed.DisposeAsync();

        Assert.Equal("1|a,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task An_error_and_a_refused_result_undo_their_request_only()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAsync<MySqlException>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2"),
                (StatementKind.Insert, "INSERT INTO items VALUES (1, 'dup')")),
            null,
            default));
        Assert.True(transaction.IsOpen);
        var refused = await transaction.ExecuteAsync(Rename(3, "z"), _ => false, default);

        Assert.False(refused.Accepted);
        Assert.Equal("1|x,2|b,3|c", await ScalarInside(transaction, AllRows));
        await transaction.CommitAsync();
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_cancel_undoes_its_request_and_keeps_the_transaction()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));

        await Assert.ThrowsAnyAsync<Exception>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2"),
                (StatementKind.Update, "UPDATE items SET name = 'z' WHERE id = 3 AND SLEEP(30) = 0")),
            null,
            cts.Token));

        Assert.True(transaction.IsOpen);
        await transaction.CommitAsync();
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_lock_wait_timeout_undoes_its_request_only()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE impatient() SET SESSION innodb_lock_wait_timeout = 1");
        await using var other = await BeginAsync(db);
        await other.ExecuteAsync(Rename(2, "other"), null, default);
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Call("impatient"), null, default);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        var error = await Assert.ThrowsAsync<MySqlException>(() => transaction.ExecuteAsync(
            Request(
                (StatementKind.Update, "UPDATE items SET name = 'z' WHERE id = 3"),
                (StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2")),
            null,
            default));

        Assert.Equal(1205, error.Number);
        Assert.True(transaction.IsOpen);
        await transaction.CommitAsync();
        await other.RollbackAsync();
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_deadlock_ends_the_transaction_it_rolled_back()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var first = await BeginAsync(db);
        await using var second = await BeginAsync(db);
        await first.ExecuteAsync(Rename(1, "x"), null, default);
        await second.ExecuteAsync(Rename(2, "y"), null, default);

        // Each waits for the row of the other: the server picks one of them.
        var results = await Task.WhenAll(TryAsync(first, Rename(2, "x")), TryAsync(second, Rename(1, "y")));

        var victim = results[0] is null ? second : first;
        var survivor = results[0] is null ? first : second;
        var error = Assert.IsType<MySqlException>(Assert.Single(results, result => result is not null));
        Assert.Equal(1213, error.Number);
        Assert.False(victim.IsOpen);
        Assert.True(survivor.IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(victim.CommitAsync);
        await survivor.CommitAsync();
        var name = ReferenceEquals(survivor, first) ? "x" : "y";
        Assert.Equal($"1|{name},2|{name},3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_procedure_that_commits_ends_the_transaction_and_nothing_after_it_is_kept()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE committer() COMMIT");
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        // The UPDATE would commit by itself with autocommit on.
        await transaction.ExecuteAsync(
            Request((StatementKind.Execute, "CALL committer()"), (StatementKind.Update, "UPDATE items SET name = 'y' WHERE id = 2")),
            null,
            default);

        Assert.False(transaction.IsOpen);
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_procedure_that_commits_and_then_fails_ends_the_transaction()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE broken() BEGIN COMMIT; INSERT INTO items VALUES (1, 'dup'); END");
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAsync<MySqlException>(() => transaction.ExecuteAsync(Call("broken"), null, default));

        Assert.False(transaction.IsOpen);
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task A_procedure_that_does_not_end_the_transaction_stays_pending()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE renamer() UPDATE items SET name = 'p' WHERE id = 1");
        await using var transaction = await BeginAsync(db);

        await transaction.ExecuteAsync(Call("renamer"), null, default);

        Assert.True(transaction.IsOpen);
        Assert.Equal("1|a,2|b,3|c", await db.ScalarAsync(AllRows));
        await transaction.CommitAsync();
        Assert.Equal("1|p,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task Ddl_ends_the_transaction_with_a_commit_that_is_noticed()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        // The Console commits first and runs DDL by itself (DdlCommits); this is what would happen otherwise.
        await transaction.ExecuteAsync(Request((StatementKind.Ddl, "CREATE TABLE t2 (a INT)")), null, default);

        Assert.True(new MySqlProvider().DdlCommits);
        Assert.False(transaction.IsOpen);
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    [MySqlFact]
    public async Task The_protections_of_a_request_hold_inside_the_transaction()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE notes (id INT PRIMARY KEY) ENGINE = MyISAM");
        await db.RunAsync("INSERT INTO notes VALUES (1)");
        await using var transaction = await BeginAsync(db);
        await transaction.ExecuteAsync(Rename(1, "x"), null, default);

        await Assert.ThrowsAnyAsync<DbException>(() => transaction.ExecuteAsync(
            Request((StatementKind.Select, "SELECT 1; DELETE FROM items")), null, default));
        await Assert.ThrowsAnyAsync<DbException>(() => transaction.ExecuteAsync(
            new ExecutionRequest
            {
                Statements = [new SqlStatement { Kind = StatementKind.Delete, Text = "DELETE FROM notes", ReferencedObjects = ["notes"] }],
                MaxAffectedRows = 10,
            },
            null,
            default));

        Assert.True(transaction.IsOpen);
        Assert.Equal("STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION", await ScalarInside(transaction, "SELECT @@sql_mode"));
        await transaction.CommitAsync();
        Assert.Equal("1|x,2|b,3|c", await db.ScalarAsync(AllRows));
        Assert.Equal("1", await db.ScalarAsync("SELECT COUNT(*) FROM notes"));
    }

    [MySqlFact]
    public async Task A_reused_connection_commits_by_itself_again()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        var transaction = await BeginAsync(db);
        await transaction.RollbackAsync();

        var after = await new MySqlProvider().ExecuteAsync(
            MySqlServer.Profile(db.Name),
            MySqlServer.Admin.Password,
            Request((StatementKind.Select, "SELECT @@autocommit")),
            default);

        Assert.Equal(1L, after.Statements[0].Result!.Rows[0][0]);
    }

    [MySqlFact]
    public async Task A_killed_connection_ends_the_transaction_without_a_commit()
    {
        await using var db = await TempMySqlDatabase.CreateAsync();
        await using var running = await BeginAsync(db);
        await running.ExecuteAsync(Rename(1, "x"), null, default);
        await KillAsync(db, running);
        await Assert.ThrowsAnyAsync<Exception>(() => running.ExecuteAsync(Rename(2, "y"), null, default));
        Assert.False(running.IsOpen);

        await using var committing = await BeginAsync(db);
        await committing.ExecuteAsync(Rename(1, "x"), null, default);
        await KillAsync(db, committing);
        await Assert.ThrowsAnyAsync<Exception>(committing.CommitAsync);
        Assert.False(committing.IsOpen);

        Assert.Equal("1|a,2|b,3|c", await db.ScalarAsync(AllRows));
    }

    private static async Task<Exception?> TryAsync(IDatabaseTransaction transaction, ExecutionRequest request)
    {
        try
        {
            await transaction.ExecuteAsync(request, null, default);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task KillAsync(TempMySqlDatabase db, IDatabaseTransaction transaction)
    {
        var id = Convert.ToString(await ScalarInside(transaction, "SELECT CONNECTION_ID()"), CultureInfo.InvariantCulture);
        await db.RunAsync($"KILL {id}");
        await Task.Delay(500);
    }
}
