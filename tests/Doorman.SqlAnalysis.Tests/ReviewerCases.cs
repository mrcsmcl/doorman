using Doorman.Core;
using AnalysisResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>Adversarial cases added during review: SQL that tries to look like a read.</summary>
public sealed class ReviewerCases
{
    private static AnalysisResult Analyze(string sql, DatabaseKind dialect) => new SqlAnalyzer().Analyze(sql, dialect);

    [Theory]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.MySql)]
    [InlineData((DatabaseKind)99)]
    public void Unsupported_dialect_is_an_invalid_analysis_not_an_exception(DatabaseKind dialect)
    {
        var result = Analyze("SELECT 1", dialect);

        Assert.False(result.IsValid);
        Assert.Empty(result.Statements);
        Assert.Equal(BlockReason.ParseError, result.ErrorReason);
        Assert.Contains("not supported", result.Error);
    }

    [Theory]
    [InlineData("SELECT * FROM A WHERE 1=1 /* ; */ ; DROP TABLE A", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM A WHERE 1=1 /* ; */ ; DROP TABLE A", DatabaseKind.Oracle)]
    [InlineData("SELECT 1 AS x; TRUNCATE TABLE A", DatabaseKind.SqlServer)]
    [InlineData("CREATE TABLE B AS SELECT * FROM A", DatabaseKind.Oracle)]
    [InlineData("SELECT * INTO B FROM A", DatabaseKind.SqlServer)]
    public void Structure_changes_require_ddl(string sql, DatabaseKind dialect)
    {
        var result = Analyze(sql, dialect);
        Assert.False(result.IsReadOnly);
        Assert.True(!result.IsValid || result.RequiredPermissions.Contains(SqlPermission.Ddl), sql);
    }

    [Theory]
    [InlineData("SELECT 1\nDELETE FROM A")]
    [InlineData("SELECT * FROM A\r\nUPDATE A SET X = 1")]
    [InlineData("select 1 exec('drop table a')")]
    public void SqlServer_statements_without_semicolon_are_not_a_read(string sql)
    {
        var result = Analyze(sql, DatabaseKind.SqlServer);
        Assert.False(result.IsReadOnly, sql);
    }

    [Theory]
    [InlineData("select 1; exec('drop table a')")]
    [InlineData("exec sp_executesql N'DELETE FROM A'")]
    [InlineData("EXECUTE ('DELETE FROM A')")]
    public void SqlServer_dynamic_sql_requires_procedural_code(string sql)
    {
        var result = Analyze(sql, DatabaseKind.SqlServer);
        Assert.True(result.IsValid, result.Error);
        Assert.Contains(SqlPermission.ProceduralCode, result.RequiredPermissions);
    }

    [Theory]
    [InlineData("WAITFOR DELAY '00:01:00'")]
    [InlineData("SELECT 1; WAITFOR DELAY '00:01:00'")]
    [InlineData("DBCC DROPCLEANBUFFERS")]
    [InlineData("SHUTDOWN")]
    [InlineData("KILL 52")]
    [InlineData("BACKUP DATABASE X TO DISK = 'c:\\x.bak'")]
    public void SqlServer_admin_commands_are_refused(string sql)
    {
        var result = Analyze(sql, DatabaseKind.SqlServer);
        Assert.False(result.IsValid, sql);
    }

    [Theory]
    [InlineData("SELECT * FROM A UNION SELECT * FROM B@L", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM A WHERE X IN (SELECT Y FROM B@L)", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1')", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=x').db.dbo.t", DatabaseKind.SqlServer)]
    public void Remote_access_anywhere_requires_permission(string sql, DatabaseKind dialect)
    {
        var result = Analyze(sql, dialect);
        Assert.Contains(SqlPermission.RemoteObjects, result.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT 1 AS [;DELETE FROM A]", DatabaseKind.SqlServer)]
    [InlineData("SELECT 'x'';DELETE FROM A;--' FROM DUAL", DatabaseKind.Oracle)]
    [InlineData("SELECT \"; DROP TABLE A\" FROM DUAL", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM A\nUNION ALL\nSELECT * FROM B", DatabaseKind.SqlServer)]
    [InlineData("SELECT CASE WHEN 1=1 THEN 'UPDATE' END AS x", DatabaseKind.SqlServer)]
    [InlineData("SELECT TOP 1 name FROM sys.tables FOR XML PATH('')", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM A OPTION (RECOMPILE)", DatabaseKind.SqlServer)]
    [InlineData("SELECT 'ção' FROM DUAL", DatabaseKind.Oracle)]
    [InlineData("select * from a; -- trailing comment", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM A WITH (NOLOCK) WHERE B = 'FOR UPDATE'", DatabaseKind.SqlServer)]
    public void Plain_reads_with_tricky_text_stay_reads(string sql, DatabaseKind dialect)
    {
        var result = Analyze(sql, dialect);
        Assert.True(result.IsReadOnly, $"{sql} → {result.Error}");
        Assert.Single(result.Statements);
    }

    [Fact]
    public void Go_batches_are_split_and_classified()
    {
        var result = Analyze("INSERT INTO A VALUES (1)\nGO\nSELECT 1", DatabaseKind.SqlServer);
        Assert.Equal([StatementKind.Insert, StatementKind.Select], result.Statements.Select(s => s.Kind));
        Assert.Contains(SqlPermission.Insert, result.RequiredPermissions);
        Assert.Contains(SqlPermission.MultipleStatements, result.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT * FROM A WITH (TABLOCKX)")]
    [InlineData("SELECT * FROM A WITH (HOLDLOCK)")]
    public void SqlServer_lock_hints_require_row_locking(string sql)
    {
        var result = Analyze(sql, DatabaseKind.SqlServer);
        Assert.Contains(SqlPermission.RowLocking, result.RequiredPermissions);
    }
}
