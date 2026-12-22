using Doorman.Core;
using Doorman.SqlAnalysis;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// SQL that a real server accepts and that reads the table SECRET, one row with 'LEAK': the analyzer must list the table.
/// </summary>
public sealed class HiddenTableLocalDbTests
{
    [LocalDbFact]
    public async Task Every_form_the_server_accepts_lists_the_table_it_reads()
    {
        string[] statements =
        [
            "SELECT V FROM (SECRET JOIN ITEMS ON ID = 1)",
            "SELECT V FROM ITEMS i JOIN (SECRET JOIN ITEMS j ON j.ID = 1) ON i.ID = 1",
            "SELECT V FROM ((SELECT 1 AS X) q CROSS JOIN SECRET)",
            "WITH a AS (SELECT * FROM SECRET), SECRET AS (SELECT 1 AS X) SELECT * FROM a",
            "WITH SECRET AS (SELECT 1 AS X) SELECT * FROM dbo.SECRET",
            "WITH [dbo.SECRET] AS (SELECT 1 AS X) SELECT * FROM dbo.SECRET",
            "SELECT V FROM ..SECRET",
            "SELECT V FROM .SECRET",
            "SELECT V FROM [SECRET ]",
            "SELECT V FROM {oj SECRET LEFT OUTER JOIN ITEMS ON ID = 1}",
            "SELECT V FROM (SELECT TOP (1) ID FROM ITEMS) start, SECRET",
            "SELECT V FROM (SELECT TOP (1) ID FROM ITEMS) output, SECRET",
            "SELECT V FROM ITEMS /* /* */ ' */ JOIN SECRET ON ID = 1 -- '",
            "SELECT V FROM ITEMS --\r JOIN SECRET ON ID = 1",
            "SELECT V FROM ITEMS i JOIN ITEMS j ON i.ID = 1 AND j.ID = 0x1JOIN SECRET ON 1=1",
            "SELECT V FROM ITEMS i JOIN ITEMS j ON i.ID = 1 AND j.ID = 1e0JOIN SECRET ON 1=1",
            "SELECT V FROM\u200BSECRET",
        ];

        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE SECRET (V VARCHAR(10)); INSERT INTO SECRET VALUES ('LEAK');");
        var analyzer = new SqlAnalyzer();
        foreach (var sql in statements)
        {
            Assert.Equal(["LEAK"], await db.RowsAsync(sql));
            var analysis = analyzer.Analyze(sql, DatabaseKind.SqlServer);
            Assert.True(analysis.IsValid, $"{sql} -> {analysis.Error}");
            Assert.Contains(
                analysis.Statements[0].ReferencedObjects,
                name => string.Equals(name.Split('.')[^1], "SECRET", StringComparison.OrdinalIgnoreCase));
        }
    }

    [LocalDbFact]
    public async Task Statistics_glued_to_a_select_return_values_of_the_table_and_are_refused()
    {
        const string sql = "SELECT 1 AS X WHERE 1 = 0 DBCC SHOW_STATISTICS('SECRET', 'S') WITH HISTOGRAM, NO_INFOMSGS";
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE SECRET (V VARCHAR(10)); INSERT INTO SECRET VALUES ('LEAK'); CREATE STATISTICS S ON SECRET (V) WITH FULLSCAN;");
        await db.RunAsync(sql);
        Assert.StartsWith("LEAK|", Assert.Single(await db.RowsAsync(sql[sql.IndexOf("DBCC", StringComparison.Ordinal)..])));

        Assert.False(new SqlAnalyzer().Analyze(sql, DatabaseKind.SqlServer).IsValid);
    }

    [LocalDbFact]
    public async Task System_functions_that_return_values_of_the_table_are_code()
    {
        const string histogram = "SELECT CAST(range_high_key AS VARCHAR(10)) FROM sys.dm_db_stats_histogram(OBJECT_ID('SECRET'), 2)";
        const string log = "SELECT 'LEAK' FROM sys.fn_dblog(NULL, NULL) WHERE CONVERT(VARCHAR(200), [RowLog Contents 0], 2) LIKE '%4C45414B%'";
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE SECRET (V VARCHAR(10)); INSERT INTO SECRET VALUES ('LEAK'); CREATE STATISTICS S ON SECRET (V) WITH FULLSCAN;");

        // A checkpoint empties the log of what is finished: the write stays open while the log is read.
        const string logOfOpenWrite = "SET NOCOUNT ON; BEGIN TRAN; INSERT INTO SECRET VALUES ('LEAK'); " + log + "; ROLLBACK;";
        foreach (var (sql, run) in new[] { (histogram, histogram), (log, logOfOpenWrite) })
        {
            Assert.Contains("LEAK", await db.RowsAsync(run));
            Assert.Contains(SqlPermission.ProceduralCode, new SqlAnalyzer().Analyze(sql, DatabaseKind.SqlServer).RequiredPermissions);
        }
    }

    [LocalDbFact]
    public async Task A_write_inside_a_from_runs_and_needs_its_permission()
    {
        const string sql = "INSERT INTO SECRET SELECT NAME FROM (DELETE TOP (1) ITEMS OUTPUT deleted.NAME) d WHERE 1 = 0";
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE SECRET (V VARCHAR(10))");
        await db.RunAsync(sql);
        Assert.Equal(2, await db.CountAsync());

        var analysis = new SqlAnalyzer().Analyze(sql, DatabaseKind.SqlServer);
        Assert.Contains(SqlPermission.Delete, analysis.RequiredPermissions);
        Assert.Contains("ITEMS", analysis.Statements[0].ReferencedObjects);
    }
}
