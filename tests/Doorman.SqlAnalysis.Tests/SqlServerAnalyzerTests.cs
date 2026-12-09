using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

public sealed class SqlServerAnalyzerTests
{
    [Fact]
    public void Top_select_references_schema_qualified_table()
    {
        var r = SqlTestHelper.SqlServer("SELECT TOP 10 * FROM dbo.Cliente");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Equal(new[] { "dbo.Cliente" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Select_into_is_ddl_and_not_read_only()
    {
        var r = SqlTestHelper.SqlServer("SELECT * INTO #tmp FROM A");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.Statements[0].IsSelectInto);
        Assert.Equal(new[] { SqlPermission.Ddl }, SqlTestHelper.Perms(r));
        Assert.False(r.IsReadOnly);
    }

    [Theory]
    [InlineData("SELECT * FROM A WITH (UPDLOCK)")]
    [InlineData("SELECT * FROM A WITH (XLOCK, ROWLOCK)")]
    [InlineData("SELECT * FROM A WITH (HOLDLOCK)")]
    public void Locking_hints_need_row_locking(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.True(r.Statements[0].HasRowLocking);
        Assert.Equal(new[] { SqlPermission.RowLocking }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("SELECT * FROM A WITH (NOLOCK)")]
    [InlineData("SELECT * FROM A (NOLOCK)")]
    public void Nolock_hint_does_not_lock(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.False(r.Statements[0].HasRowLocking);
        Assert.Empty(r.RequiredPermissions);
        Assert.True(r.IsReadOnly);
    }

    [Theory]
    [InlineData(";WITH c AS (SELECT 1 AS x) DELETE FROM T WHERE Id IN (SELECT x FROM c)", StatementKind.Delete)]
    [InlineData("WITH c AS (SELECT 1 AS x) SELECT * FROM c", StatementKind.Select)]
    [InlineData("WITH c AS (SELECT 1 AS x), d AS (SELECT 2 AS y) UPDATE t SET a = 1", StatementKind.Update)]
    public void Cte_followed_by_dml_is_classified_by_main_statement(string sql, StatementKind kind)
    {
        var r = SqlTestHelper.SqlServer(sql);
        SqlTestHelper.AssertSingle(r, kind);
    }

    [Fact]
    public void Cte_name_is_not_a_referenced_object()
    {
        var r = SqlTestHelper.SqlServer("WITH c AS (SELECT 1 AS x) SELECT * FROM c");
        Assert.Empty(SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Four_part_name_is_remote()
    {
        var r = SqlTestHelper.SqlServer("SELECT * FROM [Srv].[Db].[dbo].[Tab]");
        Assert.True(r.Statements[0].UsesRemoteObjects);
        Assert.Equal(new[] { SqlPermission.RemoteObjects }, SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Openquery_is_remote()
    {
        var r = SqlTestHelper.SqlServer("SELECT * FROM OPENQUERY(Srv, 'SELECT 1')");
        Assert.True(r.Statements[0].UsesRemoteObjects);
    }

    [Fact]
    public void Three_part_name_is_not_remote()
    {
        var r = SqlTestHelper.SqlServer("SELECT * FROM OtherDb.dbo.Tab");
        Assert.False(r.Statements[0].UsesRemoteObjects);
        Assert.Empty(r.RequiredPermissions);
    }

    [Fact]
    public void Bracketed_identifier_with_space_is_normalized()
    {
        var r = SqlTestHelper.SqlServer("SELECT * FROM [My Table]");
        Assert.Equal(new[] { "My Table" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Unicode_literal_with_semicolon_is_one_select()
    {
        var r = SqlTestHelper.SqlServer("SELECT N'it''s; DELETE' AS x");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
    }

    [Theory]
    [InlineData("EXEC dbo.Proc @a = 1")]
    [InlineData("EXECUTE sp_who")]
    [InlineData("exec('select 1')")]
    public void Exec_is_execute(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal(new[] { SqlPermission.ProceduralCode }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("DECLARE @x INT = 1; SELECT @x")]
    [InlineData("IF EXISTS (SELECT 1 FROM A) BEGIN UPDATE A SET X = 1 END")]
    [InlineData("SET @x = 1; SELECT @x")]
    public void Procedural_batch_is_one_procedural_block(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.ProceduralBlock);
        Assert.Equal(new[] { SqlPermission.ProceduralCode }, SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Go_separates_batches()
    {
        var r = SqlTestHelper.SqlServer("SELECT 1\nGO\nSELECT 2");
        Assert.Equal(new[] { StatementKind.Select, StatementKind.Select }, SqlTestHelper.Kinds(r));
        Assert.Equal(new[] { SqlPermission.MultipleStatements }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("BEGIN TRAN")]
    [InlineData("BEGIN TRANSACTION")]
    [InlineData("COMMIT TRAN")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVE TRAN x")]
    public void Transaction_control_is_refused(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Contains("Doorman controls transactions", r.Error);
    }

    [Theory]
    [InlineData("TRUNCATE TABLE A")]
    [InlineData("CREATE INDEX IX ON A (X)")]
    [InlineData("DROP TABLE IF EXISTS A")]
    public void Ddl_statements_need_ddl_permission(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
        Assert.Equal(new[] { SqlPermission.Ddl }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("USE OtherDb")]
    [InlineData("SET NOCOUNT ON")]
    public void Session_statements_are_refused(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Equal(StatementKind.Other, r.Statements[0].Kind);
    }

    [Fact]
    public void Insert_select_references_both_tables()
    {
        var r = SqlTestHelper.SqlServer("INSERT INTO A SELECT * FROM B");
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal(new[] { "A", "B" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Merge_with_schema_names_is_merge()
    {
        var r = SqlTestHelper.SqlServer("MERGE dbo.T AS t USING dbo.S AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE;");
        SqlTestHelper.AssertSingle(r, StatementKind.Merge);
        Assert.Equal(new[] { "dbo.T", "dbo.S" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Version_variable_is_a_read_without_remote_objects()
    {
        var r = SqlTestHelper.SqlServer("SELECT @@VERSION");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.False(r.Statements[0].UsesRemoteObjects);
        Assert.Empty(r.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT * FROM A\nDELETE FROM A")]
    [InlineData("SELECT 1\nWITH x AS (SELECT 1 AS y) DELETE FROM A")]
    [InlineData("SELECT 1\nIF EXISTS (SELECT 1 FROM A) DELETE FROM A")]
    [InlineData("SELECT 1\nCOMMIT")]
    public void Statement_without_semicolon_cannot_hide_a_second_statement(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Contains(r.Statements, s => s.Kind == StatementKind.Other || s.Kind == StatementKind.TransactionControl);
    }

    [Theory]
    [InlineData("ALTER TABLE A DROP COLUMN X", StatementKind.Ddl)]
    [InlineData("DROP TABLE IF EXISTS A", StatementKind.Ddl)]
    [InlineData("MERGE dbo.T AS t USING dbo.S AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE", StatementKind.Merge)]
    [InlineData("WITH c AS (SELECT 1 AS x) UPDATE t SET a = 1", StatementKind.Update)]
    [InlineData("ALTER TABLE A ADD CONSTRAINT FK_A FOREIGN KEY (X) REFERENCES B (Y) ON DELETE CASCADE", StatementKind.Ddl)]
    public void Clauses_that_look_like_keywords_stay_one_statement(string sql, StatementKind kind)
    {
        var r = SqlTestHelper.SqlServer(sql);
        SqlTestHelper.AssertSingle(r, kind);
    }

    [Fact]
    public void Dml_after_semicolon_in_plain_batch_is_classified_separately()
    {
        var r = SqlTestHelper.SqlServer("SELECT 1; IF 1 = 1 DELETE FROM A");
        Assert.Equal(new[] { StatementKind.Select, StatementKind.Other }, SqlTestHelper.Kinds(r));
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
    }
}
