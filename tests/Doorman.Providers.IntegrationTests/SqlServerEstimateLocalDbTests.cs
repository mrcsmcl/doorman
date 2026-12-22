using Doorman.Core;
using Microsoft.Data.SqlClient;

namespace Doorman.Providers.IntegrationTests;

/// <summary>The row estimate read from SHOWPLAN_XML on a real server.</summary>
public sealed class SqlServerEstimateLocalDbTests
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

    private static Task<long?> Estimate(TempDatabase db, string sql) =>
        Provider.EstimateRowsAsync(Profile(db), null, Select(sql), 30, CancellationToken.None);

    [LocalDbFact]
    public async Task Estimates_the_rows_the_statement_returns()
    {
        await using var db = await TempDatabase.CreateAsync();

        Assert.Equal(3, await Estimate(db, "SELECT * FROM ITEMS"));
        Assert.Equal(27, await Estimate(db, "SELECT A.ID FROM ITEMS A CROSS JOIN ITEMS B CROSS JOIN ITEMS C"));
        Assert.Equal(1, await Estimate(db, "SELECT COUNT(*) FROM ITEMS"));
        Assert.Equal(1, await Estimate(db, "SELECT 1"));
    }

    [LocalDbFact]
    public async Task Estimates_a_statement_whose_parameters_are_only_declared()
    {
        await using var db = await TempDatabase.CreateAsync();

        Assert.Equal(1, await Estimate(
            db, "DECLARE @ID bigint, @NOME nvarchar(4000);\nWITH Q AS (SELECT * FROM ITEMS) SELECT * FROM Q WHERE ID = @ID"));
        await Assert.ThrowsAsync<SqlException>(() => Estimate(db, "SELECT * FROM ITEMS WHERE ID = @ID"));
    }

    [LocalDbFact]
    public async Task Does_not_run_the_statement_and_leaves_the_pooled_connection_running_queries()
    {
        await using var db = await TempDatabase.CreateAsync();

        // Running this one fails with a division by zero (see SqlServerExplainLocalDbTests).
        Assert.NotNull(await Estimate(db, "SELECT 1 / (ID - ID) FROM ITEMS"));
        await Assert.ThrowsAsync<SqlException>(() => Estimate(db, "SELECT * FROM TABELA_INEXISTENTE"));

        var result = await Provider.ExecuteAsync(
            Profile(db),
            null,
            new ExecutionRequest { ReadOnly = true, Statements = [Select("SELECT ID FROM ITEMS")] },
            CancellationToken.None);
        Assert.Equal(3, Assert.Single(result.Statements).Result!.Rows.Count);
    }
}
