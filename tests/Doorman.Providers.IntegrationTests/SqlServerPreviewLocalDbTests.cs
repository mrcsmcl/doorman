using Doorman.Core;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// ExecuteWithConfirmationAsync on LocalDB. The statement loop, limits and rollback live in the shared runner, so
/// these tests cover the SQL Server provider and the shared logic; Oracle has no database here.
/// </summary>
public sealed class SqlServerPreviewLocalDbTests
{
    private static readonly SqlServerProvider Provider = new();

    private static ConnectionProfile Profile(TempDatabase db) => new()
    {
        Name = "LOCALDB_TEST",
        Kind = DatabaseKind.SqlServer,
        DataSource = LocalDb.Instance,
        Database = db.Name,
        UseWindowsAuthentication = true,
    };

    private static SqlStatement Statement(string text, StatementKind kind) => new() { Text = text, Kind = kind };

    private static ExecutionRequest Update(int maxAffected = 5) => new()
    {
        MaxAffectedRows = maxAffected,
        Statements = [Statement("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update)],
    };

    [LocalDbFact]
    public async Task Confirm_true_commits_and_persists()
    {
        await using var db = await TempDatabase.CreateAsync();
        ExecutionResult? seen = null;

        var result = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, Update(), (executed, _) =>
            {
                seen = executed;
                return Task.FromResult(true);
            }, CancellationToken.None);

        Assert.True(result.Committed);
        Assert.Equal(1, Assert.Single(seen!.Statements).AffectedRows);
        Assert.Equal("z", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Confirm_false_rolls_back()
    {
        await using var db = await TempDatabase.CreateAsync();

        var result = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, Update(), (_, _) => Task.FromResult(false), CancellationToken.None);

        Assert.False(result.Committed);
        Assert.Equal(1, Assert.Single(result.Statements).AffectedRows);
        Assert.Equal("a", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Limit_exceeded_throws_before_confirm_and_rolls_back()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            MaxAffectedRows = 2,
            Statements = [Statement("DELETE FROM ITEMS", StatementKind.Delete)],
        };
        var confirmed = false;

        var ex = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(() =>
            Provider.ExecuteWithConfirmationAsync(
                Profile(db), null, request, (_, _) =>
                {
                    confirmed = true;
                    return Task.FromResult(true);
                }, CancellationToken.None));

        Assert.Equal(3, ex.Actual);
        Assert.False(confirmed);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Confirm_that_throws_rolls_back_and_propagates()
    {
        await using var db = await TempDatabase.CreateAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Provider.ExecuteWithConfirmationAsync(
                Profile(db), null, Update(), (_, _) => throw new InvalidOperationException("boom"), CancellationToken.None));

        Assert.Equal("a", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Cancellation_while_waiting_rolls_back()
    {
        await using var db = await TempDatabase.CreateAsync();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Provider.ExecuteWithConfirmationAsync(
                Profile(db), null, Update(), async (_, ct) =>
                {
                    await cts.CancelAsync();
                    await Task.Delay(Timeout.Infinite, ct);
                    return true;
                }, cts.Token));

        Assert.Equal("a", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Locks_are_held_while_confirm_is_pending_and_released_after_rollback()
    {
        await using var db = await TempDatabase.CreateAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, Update(), async (_, _) =>
            {
                reached.SetResult();
                return await decision.Task;
            }, CancellationToken.None);
        await reached.Task;

        // The transaction is open: another connection cannot touch the row.
        Assert.False(await db.TryUpdateRowOneAsync("other"));

        decision.SetResult(false);
        var result = await running;

        Assert.False(result.Committed);
        Assert.True(await db.TryUpdateRowOneAsync("other"));
        Assert.Equal("other", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task Requests_that_are_not_pure_writes_are_refused_before_connecting()
    {
        await using var db = await TempDatabase.CreateAsync();
        var mixed = new ExecutionRequest
        {
            Statements =
            [
                Statement("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update),
                Statement("SELECT * FROM ITEMS", StatementKind.Select),
            ],
        };
        var readOnly = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("UPDATE ITEMS SET NAME = N'z'", StatementKind.Update)],
        };

        await Assert.ThrowsAsync<ArgumentException>(() => Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, mixed, (_, _) => Task.FromResult(true), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, readOnly, (_, _) => Task.FromResult(true), CancellationToken.None));
        Assert.Equal("a", await db.NameAsync(1));
    }
}
