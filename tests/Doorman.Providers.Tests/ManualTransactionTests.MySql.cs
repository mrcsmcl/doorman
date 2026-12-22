using System.Data;
using Doorman.Core;

namespace Doorman.Providers.Tests;

/// <summary>MySQL: the savepoint of the request is the only sign that the server ended the transaction.</summary>
public sealed partial class ManualTransactionTests
{
    private const string AutocommitOff = "SET SESSION autocommit = 0";

    [Fact]
    public async Task MySql_pins_the_session_marks_and_releases_each_run()
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new MySqlProvider(), connection);

        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);
        await transaction.CommitAsync();

        Assert.Equal(
            ["begin", AutocommitOff, Save, MySqlProvider.SessionStatement, "UPDATE a", "SELECT 1", Release, "commit", "close"],
            connection.Log);
    }

    [Fact]
    public async Task MySql_error_that_keeps_the_savepoint_undoes_only_the_run()
    {
        // A lock wait timeout (1205) by default, a duplicate key, a cancel...
        var connection = new ScriptedConnection();
        connection.Fail("bad");
        await using var transaction = await BeginAsync(new MySqlProvider(), connection);
        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);

        await Assert.ThrowsAsync<ScriptedException>(() => transaction.ExecuteAsync(Request("bad"), null, default));

        Assert.True(transaction.IsOpen);
        Assert.Equal(["bad", "SELECT 1", Restore, Release], connection.Log.TakeLast(4));
        await transaction.CommitAsync();
        Assert.Contains("commit", connection.Log);
    }

    [Fact]
    public async Task MySql_error_that_took_the_savepoint_ends_the_transaction()
    {
        // A deadlock (1213), or a procedure that committed before failing.
        var connection = new ScriptedConnection();
        connection.Fail("bad", Restore);
        await using var transaction = await BeginAsync(new MySqlProvider(), connection);
        await transaction.ExecuteAsync(Request("UPDATE a"), null, default);

        var error = await Assert.ThrowsAsync<ScriptedException>(() => transaction.ExecuteAsync(Request("bad"), null, default));

        Assert.Equal("bad", error.Message);
        Assert.False(transaction.IsOpen);
        Assert.Equal(["rollback", "close"], connection.Log.TakeLast(2));
        await Assert.ThrowsAsync<InvalidOperationException>(transaction.CommitAsync);
        Assert.DoesNotContain("commit", connection.Log);
    }

    [Fact]
    public async Task MySql_code_that_committed_and_succeeded_ends_the_transaction()
    {
        var connection = new ScriptedConnection();
        await using var transaction = await BeginAsync(new MySqlProvider(), connection);
        connection.Fail(Release);

        var run = await transaction.ExecuteAsync(Request("CALL p()", StatementKind.Execute), null, default);

        Assert.True(run.Accepted); // it ran: what it left behind is not known
        Assert.False(transaction.IsOpen);
        Assert.False(transaction.WasRestarted);
        Assert.Equal([Release, "rollback", "close"], connection.Log.TakeLast(3));
        Assert.DoesNotContain("commit", connection.Log);
    }

    [Theory]
    [InlineData("MyISAM", false)]
    [InlineData(null, true)]
    public async Task MySql_refuses_a_table_without_transactions_and_keeps_the_transaction(string? engine, bool runs)
    {
        var connection = new ScriptedConnection
        {
            Rows = text =>
            {
                var table = new DataTable();
                table.Columns.Add("ENGINE", typeof(string));
                if (engine is not null && text.Contains("information_schema", StringComparison.Ordinal))
                {
                    table.Rows.Add(engine);
                }

                return table;
            },
        };
        await using var transaction = await BeginAsync(new MySqlProvider(), connection);
        var request = Request("UPDATE a") with
        {
            Statements = [new SqlStatement { Text = "UPDATE a", Kind = StatementKind.Update, ReferencedObjects = ["a"] }],
        };

        if (runs)
        {
            await transaction.ExecuteAsync(request, null, default);
        }
        else
        {
            var error = await Assert.ThrowsAsync<MySqlRefusalException>(() => transaction.ExecuteAsync(request, null, default));
            Assert.Contains("MyISAM", error.Message);
        }

        Assert.Equal(runs, connection.Log.Contains("UPDATE a"));
        Assert.Contains(connection.Log, text => text.Contains("information_schema", StringComparison.Ordinal));
        Assert.True(transaction.IsOpen);
    }

    [Fact]
    public void MySql_commits_on_ddl() => Assert.True(new MySqlProvider().DdlCommits);
}
