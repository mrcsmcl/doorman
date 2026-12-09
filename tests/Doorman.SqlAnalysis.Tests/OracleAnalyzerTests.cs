using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

public sealed class OracleAnalyzerTests
{
    [Fact]
    public void Simple_select_is_read_only_and_references_table()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM CLIENTES");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Equal(new[] { "CLIENTES" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Joined_select_ignores_keywords_inside_strings()
    {
        var r = SqlTestHelper.Oracle("select a.handle from clientes a join familias f on f.handle = a.familia where a.nome like '%DELETE%'");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.Equal(new[] { "CLIENTES", "FAMILIAS" }, SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("-- DROP TABLE X\nSELECT 1 FROM DUAL")]
    [InlineData("/* UPDATE */ SELECT 1 FROM DUAL")]
    [InlineData("SELECT /*+ INDEX(a) */ * FROM A a")]
    [InlineData("SELECT q'[it's ; DELETE]' FROM DUAL")]
    [InlineData("SELECT q'!a;b!' FROM DUAL")]
    [InlineData("SELECT nq'{x;y}' FROM DUAL")]
    [InlineData("SELECT q'<a'b>' FROM DUAL")]
    [InlineData("SELECT q'XaXbX' FROM DUAL")]
    [InlineData("SELECT * FROM A WHERE X = :p")]
    public void Comments_literals_and_binds_do_not_change_classification(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
    }

    [Fact]
    public void Two_selects_need_multiple_statements_permission()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM A; SELECT * FROM B;");
        Assert.Equal(new[] { StatementKind.Select, StatementKind.Select }, SqlTestHelper.Kinds(r));
        Assert.Equal(new[] { SqlPermission.MultipleStatements }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("SELECT * FROM A FOR UPDATE")]
    [InlineData("SELECT * FROM A FOR UPDATE NOWAIT")]
    [InlineData("SELECT * FROM A FOR UPDATE OF X SKIP LOCKED")]
    public void For_update_needs_row_locking(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.Statements[0].HasRowLocking);
        Assert.False(r.IsReadOnly);
        Assert.Equal(new[] { SqlPermission.RowLocking }, SqlTestHelper.Perms(r));
    }

    [Fact]
    public void For_update_inside_comment_is_ignored()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM A -- FOR UPDATE");
        Assert.False(r.Statements[0].HasRowLocking);
        Assert.Empty(r.RequiredPermissions);
        Assert.True(r.IsReadOnly);
    }

    [Fact]
    public void Database_link_is_remote_and_link_is_dropped_from_references()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM CLIENTES@PROD_LINK");
        Assert.True(r.Statements[0].UsesRemoteObjects);
        Assert.Equal(new[] { SqlPermission.RemoteObjects }, SqlTestHelper.Perms(r));
        Assert.Equal(new[] { "CLIENTES" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void At_sign_inside_string_is_not_remote()
    {
        var r = SqlTestHelper.Oracle("SELECT 'a@b.com' FROM DUAL");
        Assert.False(r.Statements[0].UsesRemoteObjects);
        Assert.Empty(r.RequiredPermissions);
    }

    [Fact]
    public void Insert_references_target_table()
    {
        var r = SqlTestHelper.Oracle("INSERT INTO A (X) VALUES (1)");
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal(new[] { SqlPermission.Insert }, SqlTestHelper.Perms(r));
        Assert.Equal(new[] { "A" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Update_is_classified()
    {
        var r = SqlTestHelper.Oracle("UPDATE A SET X = 1 WHERE Y = 2");
        SqlTestHelper.AssertSingle(r, StatementKind.Update);
        Assert.Equal(new[] { SqlPermission.Update }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("DELETE FROM A WHERE X = 1")]
    [InlineData("DELETE A WHERE X = 1")]
    public void Delete_is_classified(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Delete);
        Assert.Equal(new[] { SqlPermission.Delete }, SqlTestHelper.Perms(r));
        Assert.Equal(new[] { "A" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Merge_references_target_and_source()
    {
        var r = SqlTestHelper.Oracle("MERGE INTO A USING B ON (A.ID = B.ID) WHEN MATCHED THEN UPDATE SET A.X = B.X");
        SqlTestHelper.AssertSingle(r, StatementKind.Merge);
        Assert.Equal(new[] { SqlPermission.Merge }, SqlTestHelper.Perms(r));
        Assert.Equal(new[] { "A", "B" }, SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("CREATE TABLE T (X NUMBER)")]
    [InlineData("ALTER TABLE T ADD Y NUMBER")]
    [InlineData("DROP TABLE T")]
    [InlineData("TRUNCATE TABLE T")]
    [InlineData("RENAME A TO B")]
    [InlineData("GRANT SELECT ON A TO U")]
    [InlineData("REVOKE SELECT ON A FROM U")]
    [InlineData("COMMENT ON TABLE A IS 'x'")]
    public void Ddl_statements_need_ddl_permission(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
        Assert.Equal(new[] { SqlPermission.Ddl }, SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Anonymous_block_is_one_procedural_block_and_keeps_final_semicolon()
    {
        var r = SqlTestHelper.Oracle("BEGIN UPDATE A SET X=1; DELETE B; END;");
        SqlTestHelper.AssertSingle(r, StatementKind.ProceduralBlock);
        Assert.Equal(new[] { SqlPermission.ProceduralCode }, SqlTestHelper.Perms(r));
        Assert.EndsWith("END;", r.Statements[0].Text);
    }

    [Fact]
    public void Block_ends_at_slash_line_and_is_followed_by_select()
    {
        var r = SqlTestHelper.Oracle("DECLARE v NUMBER; BEGIN SELECT 1 INTO v FROM DUAL; END;\n/\nSELECT * FROM A");
        Assert.Equal(new[] { StatementKind.ProceduralBlock, StatementKind.Select }, SqlTestHelper.Kinds(r));
        Assert.Equal(new[] { SqlPermission.ProceduralCode, SqlPermission.MultipleStatements }, SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Create_procedure_block_is_ddl()
    {
        var r = SqlTestHelper.Oracle("CREATE OR REPLACE PROCEDURE P AS BEGIN NULL; END;\n/");
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
    }

    [Theory]
    [InlineData("EXEC P(1)")]
    [InlineData("EXECUTE P")]
    [InlineData("CALL P(1)")]
    public void Exec_is_execute_with_procedural_code(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal(new[] { SqlPermission.ProceduralCode }, SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVEPOINT X")]
    [InlineData("SET TRANSACTION READ WRITE")]
    public void Transaction_control_is_refused(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Equal(StatementKind.TransactionControl, r.Statements[0].Kind);
        Assert.Contains("Doorman controls transactions", r.Error);
    }

    [Theory]
    [InlineData("ALTER SESSION SET NLS_DATE_FORMAT='DD/MM/YYYY'", "ALTER SESSION is not supported.")]
    [InlineData("LOCK TABLE A IN EXCLUSIVE MODE", "LOCK TABLE is not supported.")]
    public void Unsupported_statements_are_refused(string sql, string message)
    {
        var r = SqlTestHelper.Oracle(sql);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Equal(message, r.Error);
        Assert.Equal(StatementKind.Other, r.Statements[0].Kind);
    }

    [Fact]
    public void With_clause_is_skipped_and_main_select_classified()
    {
        var r = SqlTestHelper.Oracle("WITH x AS (SELECT 1 FROM DUAL) SELECT * FROM x");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.Equal(new[] { "DUAL" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Quoted_identifier_keeps_its_case()
    {
        var r = SqlTestHelper.Oracle("select * from \"MixedCase\"");
        Assert.Equal(new[] { "MixedCase" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Schema_qualified_name_is_kept()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM SCHEMA1.TABELA T");
        Assert.Equal(new[] { "SCHEMA1.TABELA" }, SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Comma_separated_from_list_yields_all_tables()
    {
        var r = SqlTestHelper.Oracle("SELECT * FROM A, B WHERE A.X = B.X");
        Assert.Equal(new[] { "A", "B" }, SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("   ;  ")]
    [InlineData("")]
    public void Empty_input_is_a_parse_error(string sql)
    {
        var r = SqlTestHelper.Oracle(sql);
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
        Assert.Equal("No SQL statement found.", r.Error);
    }

    [Fact]
    public void Unterminated_string_is_a_parse_error()
    {
        var r = SqlTestHelper.Oracle("SELECT 'abc FROM DUAL");
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }

    [Fact]
    public void Unterminated_comment_is_a_parse_error()
    {
        var r = SqlTestHelper.Oracle("/* abc");
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }

    [Fact]
    public void Slash_terminator_is_not_part_of_the_text()
    {
        var r = SqlTestHelper.Oracle("SELECT 1 FROM DUAL\n/");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.Equal("SELECT 1 FROM DUAL", r.Statements[0].Text);
    }

    [Fact]
    public void Trailing_semicolon_is_not_part_of_the_text()
    {
        var r = SqlTestHelper.Oracle("select 1 from dual;");
        Assert.Equal("select 1 from dual", r.Statements[0].Text);
    }

    [Fact]
    public void Unbalanced_parenthesis_inside_statement_does_not_split_on_semicolon()
    {
        var r = SqlTestHelper.Oracle("SELECT (1; DELETE FROM A");
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }
}
