using Doorman.Core;
using Microsoft.Data.SqlClient;

namespace Doorman.Providers.IntegrationTests;

public sealed class SqlServerExplainLocalDbTests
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

    private static SqlStatement Select(string text) => new() { Text = text, Kind = StatementKind.Select };

    private static string[] Lines(QueryResult plan) => plan.Rows.Select(row => (string)row[0]!).ToArray();

    [LocalDbFact]
    public async Task Explain_returns_plan_lines_for_the_table_and_leaves_data_unchanged()
    {
        await using var db = await TempDatabase.CreateAsync();

        var plan = await Provider.ExplainAsync(
            Profile(db), null, Select("SELECT ID, NAME FROM ITEMS WHERE ID = 2"), 30, CancellationToken.None);

        Assert.Equal(["PLAN"], plan.Columns.Select(c => c.Name));
        var lines = Lines(plan);
        Assert.NotEmpty(lines);
        Assert.Contains(lines, line => line.Contains("ITEMS", StringComparison.OrdinalIgnoreCase));
        // The echo of the query text is dropped: what remains are plan operators.
        Assert.Contains(lines, line => line.Contains("Seek", StringComparison.OrdinalIgnoreCase) || line.Contains("Scan", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, line => line.StartsWith("SELECT ID", StringComparison.Ordinal));
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Explain_does_not_execute_the_query()
    {
        await using var db = await TempDatabase.CreateAsync();
        const string failingAtRuntime = "SELECT 1 / (ID - ID) FROM ITEMS";

        // Premise: running it really fails.
        var run = await Assert.ThrowsAsync<SqlException>(() => Provider.ExecuteAsync(
            Profile(db),
            null,
            new ExecutionRequest { ReadOnly = true, Statements = [Select(failingAtRuntime)] },
            CancellationToken.None));
        Assert.Equal(8134, run.Number);

        var plan = await Provider.ExplainAsync(Profile(db), null, Select(failingAtRuntime), 30, CancellationToken.None);

        Assert.NotEmpty(Lines(plan));
    }

    [LocalDbFact]
    public async Task Explain_turns_showplan_off_so_later_calls_still_run_queries()
    {
        await using var db = await TempDatabase.CreateAsync();
        var profile = Profile(db);

        await Provider.ExplainAsync(profile, null, Select("SELECT ID FROM ITEMS"), 30, CancellationToken.None);
        var result = await Provider.ExecuteAsync(
            profile,
            null,
            new ExecutionRequest { ReadOnly = true, Statements = [Select("SELECT ID FROM ITEMS")] },
            CancellationToken.None);

        Assert.Equal(3, Assert.Single(result.Statements).Result!.Rows.Count);
    }

    [LocalDbFact]
    public async Task Explain_of_an_invalid_query_surfaces_the_database_error()
    {
        await using var db = await TempDatabase.CreateAsync();

        await Assert.ThrowsAsync<SqlException>(() => Provider.ExplainAsync(
            Profile(db), null, Select("SELECT * FROM TABELA_INEXISTENTE"), 30, CancellationToken.None));
    }
}