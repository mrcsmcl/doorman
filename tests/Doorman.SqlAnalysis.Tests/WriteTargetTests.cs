using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>
/// The table a write touches is always among the referenced objects (blocked tables and allowed schemas check them),
/// and a write whose target cannot be read is refused. Expected objects are comma-separated, in order.
/// </summary>
public sealed class WriteTargetTests
{
    private static string Objects(SqlResult result)
    {
        Assert.True(result.IsValid, result.Error);
        Assert.Single(result.Statements);
        return string.Join(",", result.Statements[0].ReferencedObjects);
    }

    private static void AssertRefused(SqlResult result)
    {
        Assert.False(result.IsValid);
        Assert.Equal(BlockReason.StatementNotAllowed, result.ErrorReason);
        Assert.Contains(result.Statements, statement => statement.Kind == StatementKind.Other);
    }

    // ---- SQL Server ----

    [Theory]
    [InlineData("INSERT B VALUES (1)", "B")]
    [InlineData("INSERT B SELECT * FROM A", "B,A")]
    [InlineData("INSERT INTO B VALUES (1)", "B")]
    [InlineData("INSERT B DEFAULT VALUES", "B")]
    [InlineData("INSERT [dbo].[B] VALUES (1)", "dbo.B")]
    [InlineData("INSERT TOP (5) B SELECT * FROM A", "B,A")]
    [InlineData("INSERT TOP (5) PERCENT INTO B SELECT * FROM A", "B,A")]
    [InlineData("INSERT B (x, y) VALUES (1, 2)", "B")]
    [InlineData("INSERT INTO dbo.B WITH (TABLOCK) (x) SELECT x FROM A", "dbo.B,A")]
    [InlineData("INSERT B WITH (TABLOCK) (x) SELECT x FROM A", "B,A")]
    [InlineData("INSERT B OUTPUT inserted.x INTO C (x) VALUES (1)", "B,C")]
    [InlineData("INSERT INTO B OUTPUT inserted.x INTO C VALUES (1)", "B,C")]
    [InlineData("INSERT #t VALUES (1)", "#t")]
    [InlineData("INSERT INTO @t VALUES (1)", "@t")]
    public void Sql_server_insert_reports_its_target(string sql, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(StatementKind.Insert, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }

    [Theory]
    [InlineData("UPDATE TOP (5) X SET c = 1 FROM B", "X,B")]
    [InlineData("UPDATE TOP (5) X SET c = 1", "X")]
    [InlineData("UPDATE TOP(5) PERCENT X SET c = 1", "X")]
    [InlineData("UPDATE TOP (5) dbo.X SET c = 1", "dbo.X")]
    [InlineData("UPDATE TOP (@n) [X] SET c = 1", "X")]
    [InlineData("UPDATE X WITH (ROWLOCK) SET c = 1", "X")]
    [InlineData("UPDATE X SET c = 1 OUTPUT inserted.c INTO C", "X,C")]
    [InlineData("UPDATE x SET c = 1 FROM dbo.X AS x JOIN B ON B.id = x.id", "dbo.X,B")]
    [InlineData("UPDATE x SET c = 1 FROM dbo.X x WITH (NOLOCK) JOIN B ON B.id = x.id", "dbo.X,B")]
    [InlineData("UPDATE [x] SET c = 1 FROM dbo.[X] AS [x]", "dbo.X")]
    [InlineData("UPDATE TOP (5) x SET c = 1 FROM dbo.X x", "dbo.X")]
    [InlineData("UPDATE x SET c = 1 FROM B, dbo.X x", "dbo.X,B")]
    [InlineData("UPDATE @t SET x = 1", "@t")]
    [InlineData("UPDATE #t SET x = 1", "#t")]
    public void Sql_server_update_reports_its_target(string sql, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(StatementKind.Update, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }

    [Theory]
    [InlineData("DELETE TOP (5) X FROM B", "X,B")]
    [InlineData("DELETE TOP (5) FROM X", "X")]
    [InlineData("DELETE TOP (5) PERCENT X WHERE c = 1", "X")]
    [InlineData("DELETE TOP (5) dbo.X WHERE c = 1", "dbo.X")]
    [InlineData("DELETE X FROM X JOIN B ON B.id = X.id", "X,B")]
    [InlineData("DELETE FROM X FROM X JOIN B ON B.id = X.id", "X,B")]
    [InlineData("DELETE x FROM dbo.X x JOIN B b ON b.id = x.id", "dbo.X,B")]
    [InlineData("DELETE FROM x FROM dbo.X x JOIN B ON B.id = x.id", "dbo.X,B")]
    [InlineData("DELETE TOP (5) x FROM dbo.X x WHERE x.c = 1", "dbo.X")]
    [InlineData("DELETE X OUTPUT deleted.* INTO C WHERE id = 1", "X,C")]
    [InlineData("DELETE FROM X OUTPUT deleted.a, deleted.b WHERE id = 1", "X")]
    [InlineData("DELETE FROM #t", "#t")]
    [InlineData("DELETE @t", "@t")]
    public void Sql_server_delete_reports_its_target(string sql, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(StatementKind.Delete, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }

    [Theory]
    [InlineData("MERGE TOP (5) INTO T USING S ON T.id = S.id WHEN MATCHED THEN DELETE;", "T,S")]
    [InlineData("MERGE TOP (5) T USING S ON T.id = S.id WHEN MATCHED THEN DELETE;", "T,S")]
    [InlineData("MERGE T USING S ON T.id = S.id WHEN MATCHED THEN DELETE;", "T,S")]
    [InlineData("MERGE INTO T WITH (HOLDLOCK) AS t USING S ON t.id = S.id WHEN MATCHED THEN DELETE;", "T,S")]
    [InlineData("MERGE T USING (SELECT * FROM S) AS s ON T.id = s.id WHEN MATCHED THEN UPDATE SET a = 1, b = 2;", "T,S")]
    public void Sql_server_merge_reports_its_target(string sql, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(StatementKind.Merge, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }

    [Theory]
    [InlineData("WITH c AS (SELECT * FROM T) UPDATE c SET x = 1", StatementKind.Update, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) DELETE c", StatementKind.Delete, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) DELETE FROM c", StatementKind.Delete, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) INSERT INTO c VALUES (1)", StatementKind.Insert, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) UPDATE TOP (5) c SET x = 1", StatementKind.Update, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) UPDATE x SET a = 1 FROM c x", StatementKind.Update, "T")]
    [InlineData("WITH d AS (SELECT * FROM T), c AS (SELECT * FROM d) UPDATE c SET x = 1", StatementKind.Update, "T")]
    [InlineData("WITH c AS (SELECT * FROM T) UPDATE c SET x = 1 FROM c JOIN B ON B.id = c.id", StatementKind.Update, "T,B")]
    public void Sql_server_cte_target_reports_the_tables_under_it(string sql, StatementKind kind, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(kind, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }

    [Theory]
    [InlineData("UPDATE x SET c = 1 WHERE EXISTS (SELECT 1 FROM B x WHERE x.id = 1)", "x,B")] // alias of a subquery
    [InlineData("UPDATE x SET c = 1 OUTPUT inserted.c, deleted.c AS x", "x")] // OUTPUT column alias
    [InlineData("UPDATE X SET c = 1 FROM dbo.Y x", "X,dbo.Y")] // different spelling
    [InlineData("UPDATE x SET c = 1 FROM dbo.X x JOIN dbo.Y x ON 1 = 1", "x,dbo.X,dbo.Y")] // ambiguous
    [InlineData("UPDATE x SET c = 1 FROM (SELECT * FROM T) x", "x,T")] // derived table
    [InlineData("DELETE x FROM OPENQUERY(Srv, 'SELECT 1') x", "x")] // rowset function
    public void Sql_server_alias_that_is_not_certain_keeps_the_written_name(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.SqlServer(sql)));
    }

    [Theory]
    [InlineData("INSERT B EXEC dbo.p")]
    [InlineData("INSERT INTO B EXECUTE dbo.p")]
    [InlineData("WITH c AS (SELECT 1 AS x) UPDATE c SET x = 1")]
    [InlineData("WITH c AS (SELECT 1 AS x) DELETE FROM c")]
    [InlineData("WITH c AS (SELECT 1 AS x), d AS (SELECT * FROM T) DELETE FROM c")]
    [InlineData("WITH c AS (SELECT 1 AS x) UPDATE c SET x = 1 FROM c JOIN B ON B.id = c.id")]
    [InlineData("WITH c AS (SELECT 1 AS x) UPDATE y SET x = 1 FROM c y")]
    [InlineData("UPDATE dbo.fn(1) SET x = 1")]
    [InlineData("DELETE FROM dbo.fn(1)")]
    [InlineData("MERGE dbo.fn(1) USING S ON 1 = 1 WHEN MATCHED THEN DELETE;")]
    [InlineData("UPDATE TOP SET x = 1")]
    [InlineData("INSERT TOP (5) VALUES (1)")]
    [InlineData("UPDATE STATISTICS dbo.T")]
    public void Sql_server_write_without_a_clear_target_is_refused(string sql)
    {
        AssertRefused(SqlTestHelper.SqlServer(sql));
    }

    [Theory]
    [InlineData("UPDATE OPENQUERY(Srv, 'SELECT * FROM T') SET NAME = 'z'")]
    [InlineData("INSERT INTO OPENQUERY(Srv, 'SELECT * FROM T') VALUES (1)")]
    public void Sql_server_rowset_function_target_still_needs_remote_objects(string sql)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.True(r.IsValid, r.Error);
        Assert.Contains(SqlPermission.RemoteObjects, r.RequiredPermissions);
    }

    // ---- FROM lists: every item, also after a derived table, a function or a sample clause ----

    [Theory]
    [InlineData("SELECT * FROM (SELECT 1 AS x) d, SECRET", "SECRET")]
    [InlineData("SELECT * FROM dbo.fn(1) f, SECRET", "dbo.fn,SECRET")]
    [InlineData("SELECT * FROM A, (SELECT 1 AS x) d, SECRET", "A,SECRET")]
    [InlineData("SELECT * FROM A TABLESAMPLE (10 PERCENT), SECRET", "A,SECRET")]
    [InlineData("SELECT * FROM A JOIN B ON A.id = B.id, SECRET", "A,SECRET,B")]
    [InlineData("SELECT * FROM T FOR SYSTEM_TIME AS OF '2020-01-01' t, SECRET", "T,SECRET")]
    [InlineData("SELECT * FROM T FOR XML PATH(''), ROOT('r')", "T")]
    [InlineData("SELECT a, b FROM T WHERE x IN (1, 2) GROUP BY a, b ORDER BY a, b", "T")]
    [InlineData("UPDATE X SET c = 1 FROM (SELECT 1 AS y) d, SECRET", "X,SECRET")]
    public void Sql_server_from_list_reports_every_table(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.SqlServer(sql)));
    }

    [Theory]
    [InlineData("SELECT * FROM TABLE(f()) t, SECRET", "SECRET")]
    [InlineData("SELECT * FROM (SELECT 1 FROM DUAL) d, SECRET", "SECRET,DUAL")]
    [InlineData("SELECT * FROM ONLY (V), SECRET", "V,SECRET")]
    [InlineData("SELECT * FROM T PARTITION FOR (2020), SECRET", "T,SECRET")]
    public void Oracle_from_list_reports_every_table(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.Oracle(sql)));
    }

    [Theory]
    [InlineData("SELECT * FROM (SELECT 1) d, secret", "secret")]
    [InlineData("SELECT * FROM LATERAL (SELECT 1) l, secret", "secret")]
    [InlineData("SELECT * FROM a TABLESAMPLE SYSTEM (10), secret", "a,secret")]
    [InlineData("SELECT * FROM ROWS FROM (generate_series(1, 2)) r, secret", "secret")]
    [InlineData("SELECT * FROM t WINDOW w AS (ORDER BY a), w2 AS (ORDER BY b)", "t")]
    [InlineData("DELETE FROM x USING (SELECT 1) d, secret", "x,secret")]
    [InlineData("UPDATE x SET c = 1 FROM (SELECT 1) d, secret", "x,secret")]
    public void Postgres_from_list_reports_every_table(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.Postgres(sql)));
    }

    // ---- Oracle ----

    [Theory]
    [InlineData("INSERT ALL INTO A VALUES (1) INTO B VALUES (2) SELECT * FROM DUAL", "A,B,DUAL")]
    [InlineData("INSERT FIRST WHEN x > 1 THEN INTO A VALUES (1) ELSE INTO B VALUES (2) SELECT * FROM C", "A,B,C")]
    [InlineData("INSERT INTO (SELECT * FROM A) VALUES (1)", "A")]
    [InlineData("INSERT INTO TABLE(SELECT nt FROM A WHERE id = 1) VALUES (1)", "A")]
    [InlineData("INSERT /*+ APPEND */ INTO A a VALUES (1)", "A")]
    [InlineData("UPDATE (SELECT * FROM A JOIN B ON A.id = B.id) SET x = 1", "A,B")]
    [InlineData("UPDATE TABLE(SELECT nt FROM A WHERE id = 1) SET y = 1", "A")]
    [InlineData("UPDATE ONLY (V) SET x = 1", "V")]
    [InlineData("UPDATE A a SET x = 1", "A")]
    [InlineData("DELETE (SELECT * FROM A)", "A")]
    [InlineData("DELETE FROM ONLY (V)", "V")]
    [InlineData("DELETE A WHERE x = 1", "A")]
    [InlineData("DELETE FROM T RETURNING a, b INTO :x, :y", "T")]
    [InlineData("MERGE INTO T t USING S ON (t.id = S.id) WHEN MATCHED THEN UPDATE SET t.x = 1", "T,S")]
    public void Oracle_write_reports_its_target(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.Oracle(sql)));
    }

    [Theory]
    [InlineData("UPDATE TABLE(:v) SET y = 1")]
    [InlineData("DELETE TABLE(f())")]
    public void Oracle_write_without_a_table_is_refused(string sql)
    {
        AssertRefused(SqlTestHelper.Oracle(sql));
    }

    // ---- PostgreSQL ----

    [Theory]
    [InlineData("UPDATE x SET c = 1 FROM b WHERE b.id = x.id", "x,b")]
    [InlineData("UPDATE x AS y SET c = 1 FROM b, d WHERE b.id = y.id", "x,b,d")]
    [InlineData("UPDATE ONLY x SET c = 1", "x")]
    [InlineData("DELETE FROM x USING b WHERE b.id = x.id", "x,b")]
    [InlineData("DELETE FROM ONLY x AS y USING b", "x,b")]
    [InlineData("INSERT INTO x VALUES (1) ON CONFLICT (id) DO UPDATE SET c = 1", "x")]
    [InlineData("INSERT INTO x AS y SELECT a, b FROM s ON CONFLICT (id) DO UPDATE SET c = 1, d = 2", "x,s")]
    [InlineData("MERGE INTO t USING s ON t.id = s.id WHEN MATCHED THEN UPDATE SET a = 1, b = 2", "t,s")]
    public void Postgres_write_reports_its_target(string sql, string expected)
    {
        Assert.Equal(expected, Objects(SqlTestHelper.Postgres(sql)));
    }

    [Theory]
    [InlineData("WITH secret AS (SELECT * FROM a) DELETE FROM secret", "a,secret")]
    [InlineData("WITH secret AS (SELECT * FROM a) UPDATE secret SET x = 1", "a,secret")]
    [InlineData("WITH secret AS (SELECT * FROM a) INSERT INTO secret SELECT * FROM secret", "a,secret")]
    [InlineData("WITH secret AS (SELECT * FROM a) MERGE INTO secret USING a ON true WHEN MATCHED THEN DELETE", "a,secret")]
    [InlineData("WITH c AS (SELECT 1 AS x) UPDATE c SET x = 1", "c")]
    [InlineData("WITH secret AS (SELECT 1), y AS (DELETE FROM secret RETURNING *) SELECT * FROM y", "secret")]
    public void Postgres_write_target_named_like_a_cte_is_the_real_table(string sql, string expected)
    {
        // PostgreSQL opens the written table from the catalog, never from the WITH list.
        Assert.Equal(expected, Objects(SqlTestHelper.Postgres(sql)));
    }

    // ---- SQL Server procedural batches: the writes inside them are listed too ----

    [Theory]
    [InlineData("IF 1 = 1 INSERT SECRET VALUES (1)", "SECRET")]
    [InlineData("DECLARE @x INT; UPDATE TOP (5) SECRET SET a = 1", "SECRET")]
    [InlineData("IF UPDATE(col) DELETE x FROM dbo.SECRET x", "x,dbo.SECRET")]
    [InlineData("BEGIN MERGE TOP (1) SECRET USING S ON 1 = 1 WHEN MATCHED THEN UPDATE SET a = 1; END", "S,SECRET")]
    public void Sql_server_batch_lists_the_targets_of_its_writes(string sql, string expected)
    {
        var r = SqlTestHelper.SqlServer(sql);
        Assert.Equal(StatementKind.ProceduralBlock, r.Statements[0].Kind);
        Assert.Equal(expected, Objects(r));
    }
}
