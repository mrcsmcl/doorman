using Doorman.Core;

namespace Doorman.Providers.IntegrationTests;

public sealed class SqlServerProviderLocalDbTests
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

    [LocalDbFact]
    public async Task ReadOnlySelect_ReturnsRowsAndChangesNothing()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT ID, NAME FROM ITEMS ORDER BY ID", StatementKind.Select)],
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        Assert.False(result.Committed);
        var rows = Assert.Single(result.Statements).Result!;
        Assert.Equal(3, rows.Rows.Count);
        Assert.Equal(["ID", "NAME"], rows.Columns.Select(c => c.Name));
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task ReadOnlyRequest_RollsBackEvenWhenItWrites()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("INSERT INTO ITEMS VALUES (10, N'x')", StatementKind.Insert)],
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        Assert.False(result.Committed);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Write_AboveMaxAffectedRows_IsRolledBack()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            MaxAffectedRows = 2,
            Statements = [Statement("DELETE FROM ITEMS", StatementKind.Delete)],
        };

        var ex = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(
            () => Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None));

        Assert.Equal(2, ex.Limit);
        Assert.Equal(3, ex.Actual);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Write_WithinLimit_IsCommitted()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            MaxAffectedRows = 5,
            Statements =
            [
                Statement("INSERT INTO ITEMS VALUES (4, N'd')", StatementKind.Insert),
                Statement("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update),
            ],
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        Assert.True(result.Committed);
        Assert.Equal(1, result.Statements[0].AffectedRows);
        Assert.Equal(1, result.Statements[1].AffectedRows);
        Assert.Equal(4, await db.CountAsync());
    }
}
