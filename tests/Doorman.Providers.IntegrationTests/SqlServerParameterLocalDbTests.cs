using Doorman.Core;

namespace Doorman.Providers.IntegrationTests;

public sealed class SqlServerParameterLocalDbTests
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
    public async Task Select_binds_number_text_and_unused_parameters()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT ID, NAME FROM ITEMS WHERE ID >= @min AND NAME <> @skip ORDER BY ID", StatementKind.Select)],
            Parameters = new Dictionary<string, object?> { ["min"] = 2L, ["skip"] = "c", ["unused"] = "z" },
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        var rows = Assert.Single(result.Statements).Result!;
        var only = Assert.Single(rows.Rows);
        Assert.Equal(2, Convert.ToInt32(only[0]));
        Assert.Equal("b", only[1]);
    }

    [LocalDbFact]
    public async Task A_value_that_looks_like_sql_is_data_not_code()
    {
        await using var db = await TempDatabase.CreateAsync();
        var hostile = "a'; DELETE FROM ITEMS; --";
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT COUNT(*) FROM ITEMS WHERE NAME = @name", StatementKind.Select)],
            Parameters = new Dictionary<string, object?> { ["name"] = hostile },
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        Assert.Equal(0, Convert.ToInt32(Assert.Single(result.Statements).Result!.Rows[0][0]));
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Null_and_date_parameters_are_bound()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            ReadOnly = true,
            Statements = [Statement("SELECT CASE WHEN @n IS NULL THEN 1 ELSE 0 END, CAST(@d AS date)", StatementKind.Select)],
            Parameters = new Dictionary<string, object?> { ["n"] = null, ["d"] = new DateTime(2026, 1, 31) },
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        var row = Assert.Single(Assert.Single(result.Statements).Result!.Rows);
        Assert.Equal(1, Convert.ToInt32(row[0]));
        Assert.Equal(new DateTime(2026, 1, 31), Convert.ToDateTime(row[1]));
    }

    [LocalDbFact]
    public async Task A_write_with_parameters_commits()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            Statements = [Statement("UPDATE ITEMS SET NAME = @name WHERE ID = @id", StatementKind.Update)],
            Parameters = new Dictionary<string, object?> { ["id"] = 1L, ["name"] = "novo" },
        };

        var result = await Provider.ExecuteAsync(Profile(db), null, request, CancellationToken.None);

        Assert.True(result.Committed);
        Assert.Equal(1, Assert.Single(result.Statements).AffectedRows);
        Assert.Equal("novo", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task A_write_preview_binds_parameters_too()
    {
        await using var db = await TempDatabase.CreateAsync();
        var request = new ExecutionRequest
        {
            Statements = [Statement("DELETE FROM ITEMS WHERE ID = @id", StatementKind.Delete)],
            Parameters = new Dictionary<string, object?> { ["id"] = 2L },
        };

        var result = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, request, (_, _) => Task.FromResult(false), CancellationToken.None);

        Assert.False(result.Committed);
        Assert.Equal(1, Assert.Single(result.Statements).AffectedRows);
        Assert.Equal(3, await db.CountAsync());
    }
}
