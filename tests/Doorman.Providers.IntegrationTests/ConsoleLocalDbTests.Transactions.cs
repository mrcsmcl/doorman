using System.Diagnostics;
using Doorman.Core;
using Doorman.Gateway;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Manual transactions (phase 4.3) end to end on LocalDB: the real service, analyzer and provider. What is pending is seen by
/// the Console only, errors and cancels undo their own run, the grid saves inside the transaction, and leaving without an
/// answer rolls back.
/// </summary>
public sealed partial class ConsoleLocalDbTests
{
    private static Task<ConsoleResult> RunManual(Harness harness, ConnectionProfile profile, string sql, CancellationToken token = default) =>
        harness.Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = sql, Manual = true }, token);

    private static async Task<string?> NameInside(Harness harness, ConnectionProfile profile, int id)
    {
        var read = await RunManual(harness, profile, $"SELECT NAME FROM ITEMS WHERE ID = {id}");
        Assert.True(read.IsSuccess, read.Detail);
        Assert.True(read.InTransaction);
        return (string?)read.Execution!.Statements[0].Result!.Rows[0][0];
    }

    [LocalDbFact]
    public async Task Manual_runs_see_what_is_pending_until_the_commit_or_the_rollback()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);

        var first = await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'x' WHERE ID = 1");
        Assert.True(first.IsSuccess, first.Detail);
        Assert.Equal(ConsoleTransactionNote.Opened, first.Transaction);
        Assert.Equal("x", await NameInside(harness, profile, 1));
        Assert.False(await db.TryUpdateRowOneAsync("other"));
        await harness.Service.CommitAsync();
        Assert.Equal("x", await db.NameAsync(1));

        await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'y' WHERE ID = 1; DELETE FROM ITEMS WHERE ID = 3");
        Assert.Equal("y", await NameInside(harness, profile, 1));
        await harness.Service.RollbackAsync();

        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
        Assert.Null(harness.Service.Transaction);
        Assert.Equal(
            ["console", "console", "console_commit", "console", "console", "console_rollback"],
            harness.History.Entries.Select(entry => entry.Tool));
    }

    [LocalDbFact]
    public async Task An_error_or_a_cancel_inside_the_transaction_undoes_only_its_run()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'x' WHERE ID = 1");

        var failed = await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'y' WHERE ID = 2; INSERT INTO ITEMS VALUES (1, N'dup')");
        Assert.Equal(BlockReason.DatabaseError, failed.Reason);
        Assert.Equal(1, failed.ErrorStatement);
        Assert.True(failed.InTransaction);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var cancelled = await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'z' WHERE ID = 3; " + LongRead, cts.Token);
        Assert.Equal(BlockReason.CancelledByUser, cancelled.Reason);
        Assert.NotNull(harness.Service.Transaction);

        await harness.Service.CommitAsync();
        Assert.Equal(["1|x", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task A_procedure_that_rolls_back_is_shown_and_nothing_after_it_runs()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE UNDO_ALL AS ROLLBACK TRANSACTION");
        var harness = new Harness();
        var profile = harness.Add(db);
        await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'x' WHERE ID = 1");

        var result = await RunManual(harness, profile, "EXEC UNDO_ALL; UPDATE ITEMS SET NAME = N'y' WHERE ID = 2");

        Assert.False(result.IsSuccess);
        Assert.Equal(ConsoleTransactionNote.Ended, result.Transaction);
        Assert.Null(harness.Service.Transaction);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync("SELECT ID, NAME FROM ITEMS ORDER BY ID"));
    }

    [LocalDbTheory]
    [InlineData(ConsoleTransactionCause.ConnectionChange)]
    [InlineData(ConsoleTransactionCause.AutomaticVaultLock)]
    public async Task Leaving_without_an_answer_rolls_back_and_frees_the_locks(ConsoleTransactionCause cause)
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        await RunManual(harness, profile, "UPDATE ITEMS SET NAME = N'x' WHERE ID = 1");

        Assert.True(await harness.Service.LeaveAsync(cause));

        Assert.Equal("a", await db.NameAsync(1));
        Assert.True(await db.TryUpdateRowOneAsync("free"));
    }

    [LocalDbFact]
    public async Task Pending_ddl_is_undone_and_does_not_make_the_grid_or_the_plan_wait()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        await RunManual(harness, profile, "CREATE TABLE FRESH (ID INT PRIMARY KEY)");
        await RunManual(harness, profile, "INSERT INTO FRESH VALUES (7)");
        var read = await RunManual(harness, profile, "SELECT ID FROM FRESH");
        Assert.Equal(7L, Convert.ToInt64(read.Execution!.Statements[0].Result!.Rows[0][0]));

        var watch = Stopwatch.StartNew();
        var edit = await harness.Service.PrepareEditAsync(
            profile.Id, new ConsoleEditSource("FRESH", [ConsoleEditSourceItem.Star]), read.Execution.Statements[0].Result!, default);
        var plan = await harness.Service.ExplainAsync(profile.Id, "SELECT ID FROM FRESH", default);

        Assert.Equal(ConsoleEditRefusal.StructureChanged, edit.Refusal);
        Assert.Equal(ConsoleTransactionNote.StructureChanged, plan.Transaction);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Took {watch.Elapsed}.");
        await harness.Service.RollbackAsync();
        Assert.Equal(["0"], await db.RowsAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'FRESH'"));
    }

    [LocalDbFact]
    public async Task Grid_edits_join_the_transaction_and_a_missing_row_undoes_only_them()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(PeopleTable);
        var harness = new Harness();
        var profile = harness.Add(db);
        await RunManual(harness, profile, "UPDATE PEOPLE SET NAME = N'Antes' WHERE ID = 3");

        // Read and described while the same table has pending changes.
        var (plan, data) = await PrepareAsync(harness, profile, "SELECT ID, NAME FROM PEOPLE ORDER BY ID");
        Assert.Equal("Antes", data.Rows[RowOf(data, 3)][1]);
        var good = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 1), [new(1, "Ana Maria")])], PtBr);
        var saved = await harness.Service.SaveEditsAsync(plan, good.Batch!, default);
        Assert.True(saved.IsSuccess, saved.Detail);
        Assert.True(saved.InTransaction);

        await RunManual(harness, profile, "DELETE FROM PEOPLE WHERE ID = 2");
        var stale = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 3), [new(1, "x")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 2), [new(1, "y")]),
            ],
            PtBr);
        var failed = await harness.Service.SaveEditsAsync(plan, stale.Batch!, default);

        Assert.Equal((false, 1, 0), (failed.IsSuccess, failed.FailedChange, failed.FailedRows));
        Assert.NotNull(harness.Service.Transaction);
        await harness.Service.CommitAsync();
        Assert.Equal(["1|Ana Maria", "3|Antes"], await db.RowsAsync("SELECT ID, NAME FROM PEOPLE ORDER BY ID"));
    }
}
