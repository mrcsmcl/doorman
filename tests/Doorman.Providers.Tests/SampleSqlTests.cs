using Doorman.Core;

namespace Doorman.Providers.Tests;

/// <summary>
/// SQL of the write-preview sample: where SQL Server gets its OUTPUT clause, and the reads Oracle makes before and after.
/// Anything the planners are not sure about gives no plan (count only).
/// </summary>
public sealed class SampleSqlTests
{
    private static SqlStatement Statement(StatementKind kind, string text) => new() { Text = text, Kind = kind };

    private static SqlServerSamplePlan? SqlServer(StatementKind kind, string text) =>
        SqlServerSampleSql.Plan(Statement(kind, text));

    private static OracleSamplePlan? Oracle(StatementKind kind, string text) =>
        OracleSampleSql.Plan(Statement(kind, text));

    [Theory]
    [InlineData(
        "UPDATE ITEMS SET NAME = N'z' WHERE ID = 1",
        "UPDATE ITEMS SET NAME = N'z' OUTPUT deleted.*, inserted.* WHERE ID = 1",
        "ITEMS")]
    [InlineData(
        "UPDATE ITEMS SET NAME = 'z'",
        "UPDATE ITEMS SET NAME = 'z' OUTPUT deleted.*, inserted.*",
        "ITEMS")]
    [InlineData(
        "UPDATE ITEMS SET NAME = 'z' -- every row",
        "UPDATE ITEMS SET NAME = 'z' OUTPUT deleted.*, inserted.* -- every row",
        "ITEMS")]
    [InlineData(
        "UPDATE ITEMS SET NAME = 'z' -- one row\nWHERE ID = 1",
        "UPDATE ITEMS SET NAME = 'z' OUTPUT deleted.*, inserted.* -- one row\nWHERE ID = 1",
        "ITEMS")]
    [InlineData(
        "UPDATE ITEMS SET NAME = 'a WHERE b' WHERE ID = 1",
        "UPDATE ITEMS SET NAME = 'a WHERE b' OUTPUT deleted.*, inserted.* WHERE ID = 1",
        "ITEMS")]
    [InlineData(
        "UPDATE ITEMS SET NAME = (SELECT MAX(NAME) FROM OTHER WHERE OTHER.ID = ITEMS.ID) WHERE ID = 1",
        "UPDATE ITEMS SET NAME = (SELECT MAX(NAME) FROM OTHER WHERE OTHER.ID = ITEMS.ID) OUTPUT deleted.*, inserted.* WHERE ID = 1",
        "ITEMS")]
    [InlineData(
        "UPDATE i SET NAME = o.NAME FROM ITEMS i JOIN OTHER o ON o.ID = i.ID WHERE i.ID = 1",
        "UPDATE i SET NAME = o.NAME OUTPUT deleted.*, inserted.* FROM ITEMS i JOIN OTHER o ON o.ID = i.ID WHERE i.ID = 1",
        "i")]
    [InlineData(
        "UPDATE ITEMS SET NAME = 'z' OPTION (MAXDOP 1)",
        "UPDATE ITEMS SET NAME = 'z' OUTPUT deleted.*, inserted.* OPTION (MAXDOP 1)",
        "ITEMS")]
    [InlineData(
        "UPDATE TOP (10) PERCENT dbo.ITEMS WITH (ROWLOCK) SET NAME = 'z' WHERE ID > 1",
        "UPDATE TOP (10) PERCENT dbo.ITEMS WITH (ROWLOCK) SET NAME = 'z' OUTPUT deleted.*, inserted.* WHERE ID > 1",
        "dbo.ITEMS")]
    [InlineData(
        "UPDATE [dbo].[My Items] SET [Name] = 'z' WHERE [Where] = 1",
        "UPDATE [dbo].[My Items] SET [Name] = 'z' OUTPUT deleted.*, inserted.* WHERE [Where] = 1",
        "[dbo].[My Items]")]
    [InlineData(
        "WITH x AS (SELECT TOP (2) * FROM ITEMS ORDER BY ID) UPDATE x SET NAME = 'z'",
        "WITH x AS (SELECT TOP (2) * FROM ITEMS ORDER BY ID) UPDATE x SET NAME = 'z' OUTPUT deleted.*, inserted.*",
        "x")]
    [InlineData(
        "UPDATE ITEMS SET NAME = @name WHERE ID = @id",
        "UPDATE ITEMS SET NAME = @name OUTPUT deleted.*, inserted.* WHERE ID = @id",
        "ITEMS")]
    public void SqlServer_update_gets_output_after_the_set_list(string text, string expected, string target)
    {
        var plan = SqlServer(StatementKind.Update, text);

        Assert.NotNull(plan);
        Assert.Equal(expected, plan.Text);
        Assert.Equal(target, plan.Target);
        Assert.True(plan.HasAfter);
    }

    [Theory]
    [InlineData("DELETE FROM ITEMS WHERE ID = 1", "DELETE FROM ITEMS OUTPUT deleted.* WHERE ID = 1", "ITEMS")]
    [InlineData("DELETE ITEMS WHERE ID = 1", "DELETE ITEMS OUTPUT deleted.* WHERE ID = 1", "ITEMS")]
    [InlineData("DELETE FROM ITEMS", "DELETE FROM ITEMS OUTPUT deleted.*", "ITEMS")]
    [InlineData("DELETE FROM ITEMS -- all of them", "DELETE FROM ITEMS OUTPUT deleted.* -- all of them", "ITEMS")]
    [InlineData(
        "DELETE i FROM ITEMS i JOIN OTHER o ON o.ID = i.ID",
        "DELETE i OUTPUT deleted.* FROM ITEMS i JOIN OTHER o ON o.ID = i.ID",
        "i")]
    [InlineData(
        "DELETE TOP (5) FROM dbo.ITEMS WITH (ROWLOCK) WHERE ID > 1",
        "DELETE TOP (5) FROM dbo.ITEMS WITH (ROWLOCK) OUTPUT deleted.* WHERE ID > 1",
        "dbo.ITEMS")]
    [InlineData(
        "DELETE FROM ITEMS /* old */ WHERE ID < 10 OPTION (MAXDOP 1)",
        "DELETE FROM ITEMS OUTPUT deleted.* /* old */ WHERE ID < 10 OPTION (MAXDOP 1)",
        "ITEMS")]
    public void SqlServer_delete_gets_output_after_the_target(string text, string expected, string target)
    {
        var plan = SqlServer(StatementKind.Delete, text);

        Assert.NotNull(plan);
        Assert.Equal(expected, plan.Text);
        Assert.Equal(target, plan.Target);
        Assert.False(plan.HasAfter);
    }

    [Fact]
    public void SqlServer_table_variable_has_no_target_to_check()
    {
        var plan = SqlServer(StatementKind.Update, "UPDATE @t SET X = 1");

        Assert.NotNull(plan);
        Assert.Equal("UPDATE @t SET X = 1 OUTPUT deleted.*, inserted.*", plan.Text);
        Assert.Null(plan.Target);
    }

    [Theory]
    [InlineData(StatementKind.Insert, "INSERT INTO ITEMS VALUES (4, N'd')")]
    [InlineData(StatementKind.Merge, "MERGE ITEMS t USING OTHER s ON t.ID = s.ID WHEN MATCHED THEN DELETE")]
    [InlineData(StatementKind.Update, "UPDATE ITEMS SET NAME = 'z' OUTPUT inserted.ID WHERE ID = 1")]
    [InlineData(StatementKind.Delete, "DELETE FROM ITEMS OUTPUT deleted.ID INTO @gone WHERE ID = 1")]
    [InlineData(StatementKind.Update, "UPDATE srv.db.dbo.ITEMS SET NAME = 'z'")]
    [InlineData(StatementKind.Update, "UPDATE OPENQUERY(srv, 'SELECT * FROM T') SET NAME = 'z'")]
    [InlineData(StatementKind.Update, "UPDATE ITEMS SET NAME = 'z' /* a /* nested */ b */ WHERE ID = 1")]
    [InlineData(StatementKind.Update, "UPDATE ITEMS SET NAME = 'z WHERE ID = 1")]
    [InlineData(StatementKind.Update, "UPDATE ITEMS SET")]
    [InlineData(StatementKind.Update, "UPDATE TOP 5 ITEMS SET NAME = 'z'")]
    [InlineData(StatementKind.Update, "DELETE FROM ITEMS WHERE ID = 1")]
    [InlineData(StatementKind.Delete, "DELETE FROM ITEMS i WHERE i.ID = 1")]
    [InlineData(StatementKind.Delete, "WITH x AS (SELECT * FROM ITEMS) SELECT * FROM x")]
    [InlineData(StatementKind.Update, "UPDATE ITEMS SET NAME = 'z';")]
    public void SqlServer_gives_no_plan_when_unsure(StatementKind kind, string text) =>
        Assert.Null(SqlServer(kind, text));

    [Fact]
    public void Oracle_update_reads_the_rows_of_its_condition_and_rereads_them_by_rowid()
    {
        var plan = Oracle(StatementKind.Update, "UPDATE CLIENTES SET ATIVO = 0 WHERE ID = :ID");

        Assert.NotNull(plan);
        Assert.Equal(new OracleSamplePlan("CLIENTES", null, "ID = :ID", true), plan);
        Assert.Equal(
            "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE (ID = :ID\n) AND ROWNUM <= 5",
            plan.BeforeQuery(5));
        Assert.Equal(
            "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES " +
            "WHERE ROWID IN (CHARTOROWID(:doorman_rid0), CHARTOROWID(:doorman_rid1))",
            plan.AfterQuery(2));
    }

    [Theory]
    [InlineData(
        "UPDATE app.clientes c SET c.ativo = 0 WHERE c.id = 1",
        "SELECT ROWIDTOCHAR(ROWID), c.* FROM app.clientes c WHERE (c.id = 1\n) AND ROWNUM <= 5")]
    [InlineData(
        "UPDATE APP.CLIENTES SET ATIVO = 0 WHERE APP.CLIENTES.ID = 1",
        "SELECT ROWIDTOCHAR(ROWID), APP.CLIENTES.* FROM APP.CLIENTES WHERE (APP.CLIENTES.ID = 1\n) AND ROWNUM <= 5")]
    [InlineData(
        "UPDATE \"App\".\"Clientes\" SET \"Ativo\" = 0",
        "SELECT ROWIDTOCHAR(ROWID), \"App\".\"Clientes\".* FROM \"App\".\"Clientes\" WHERE ROWNUM <= 5")]
    [InlineData(
        "UPDATE /*+ INDEX(c) */ CLIENTES c SET NOME = q'[a WHERE b]' WHERE c.ID = 1 OR c.ID = 2",
        "SELECT ROWIDTOCHAR(ROWID), c.* FROM CLIENTES c WHERE (c.ID = 1 OR c.ID = 2\n) AND ROWNUM <= 5")]
    [InlineData(
        "UPDATE CLIENTES c SET NOME = (SELECT MAX(NOME) FROM OUTROS o WHERE o.ID = c.ID) WHERE c.ID = 1",
        "SELECT ROWIDTOCHAR(ROWID), c.* FROM CLIENTES c WHERE (c.ID = 1\n) AND ROWNUM <= 5")]
    [InlineData(
        "UPDATE CLIENTES SET LOG = 1 WHERE ID = 1",
        "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE (ID = 1\n) AND ROWNUM <= 5")]
    public void Oracle_update_keeps_table_alias_and_condition_as_written(string text, string expected)
    {
        var plan = Oracle(StatementKind.Update, text);

        Assert.NotNull(plan);
        Assert.True(plan.HasAfter);
        Assert.Equal(expected, plan.BeforeQuery(5));
    }

    [Theory]
    [InlineData(
        "DELETE FROM CLIENTES WHERE ID = 1",
        "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE (ID = 1\n) AND ROWNUM <= 3")]
    [InlineData(
        "DELETE CLIENTES c WHERE c.ID = 1",
        "SELECT ROWIDTOCHAR(ROWID), c.* FROM CLIENTES c WHERE (c.ID = 1\n) AND ROWNUM <= 3")]
    [InlineData(
        "DELETE FROM CLIENTES",
        "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE ROWNUM <= 3")]
    [InlineData(
        "DELETE FROM CLIENTES WHERE ID = 1 -- remove",
        "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE (ID = 1\n) AND ROWNUM <= 3")]
    [InlineData(
        "DELETE FROM CLIENTES WHERE ID = 1 -- first\n   OR ID = 2",
        "SELECT ROWIDTOCHAR(ROWID), CLIENTES.* FROM CLIENTES WHERE (ID = 1 -- first\n   OR ID = 2\n) AND ROWNUM <= 3")]
    public void Oracle_delete_reads_the_rows_it_removes(string text, string expected)
    {
        var plan = Oracle(StatementKind.Delete, text);

        Assert.NotNull(plan);
        Assert.False(plan.HasAfter);
        Assert.Equal(expected, plan.BeforeQuery(3));
    }

    [Theory]
    [InlineData(StatementKind.Insert, "INSERT INTO CLIENTES (ID) VALUES (1)")]
    [InlineData(StatementKind.Merge, "MERGE INTO CLIENTES c USING OUTROS o ON (c.ID = o.ID) WHEN MATCHED THEN UPDATE SET c.NOME = o.NOME")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES@REMOTO SET ATIVO = 0")]
    [InlineData(StatementKind.Update, "UPDATE (SELECT * FROM CLIENTES) SET ATIVO = 0")]
    [InlineData(StatementKind.Update, "UPDATE ONLY (CLIENTES) SET ATIVO = 0")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES PARTITION (P1) SET ATIVO = 0")]
    [InlineData(StatementKind.Update, "UPDATE APP.VENDAS.CLIENTES SET ATIVO = 0")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES SET ATIVO = 0 WHERE ID = 1 RETURNING NOME INTO :NOME")]
    [InlineData(StatementKind.Delete, "DELETE FROM CLIENTES WHERE ID = 1 LOG ERRORS INTO ERR$_CLIENTES")]
    [InlineData(StatementKind.Delete, "DELETE FROM TABLE(SELECT ITENS FROM PEDIDOS WHERE ID = 1)")]
    [InlineData(StatementKind.Delete, "DELETE FROM CLIENTES c, OUTROS o WHERE c.ID = o.ID")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES SET ATIVO = 0 WHERE")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES SET NOME = 'x WHERE ID = 1")]
    [InlineData(StatementKind.Update, "UPDATE CLIENTES AS c SET ATIVO = 0")]
    [InlineData(StatementKind.Delete, "UPDATE CLIENTES SET ATIVO = 0")]
    [InlineData(StatementKind.Delete, "DELETE FROM CLIENTES WHERE ID = 1;")]
    public void Oracle_gives_no_plan_when_unsure(StatementKind kind, string text) =>
        Assert.Null(Oracle(kind, text));

    [Fact]
    public void Oracle_after_query_needs_at_least_one_rowid() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new OracleSamplePlan("T", null, null, true).AfterQuery(0));
}
