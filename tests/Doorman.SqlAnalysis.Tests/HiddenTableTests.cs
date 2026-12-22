using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>
/// A table that a statement reads is always listed, or the statement is refused, so a blocked table cannot be reached by
/// writing the FROM in another way. The ordinary forms next to each one must keep working, with nothing extra listed.
/// </summary>
public sealed class HiddenTableTests
{
    private const string Escaped = "SELECT * FROM U&\"s\\0065cret\"";

    private static SqlResult Analyze(string sql, DatabaseKind dialect) => new SqlAnalyzer().Analyze(sql, dialect);

    private static void AssertListsSecret(string sql, DatabaseKind dialect)
    {
        var r = Analyze(sql, dialect);
        Assert.True(r.IsValid, $"{sql} -> {r.Error}");
        Assert.Contains(
            r.Statements.SelectMany(s => s.ReferencedObjects),
            name => string.Equals(name.Split('.')[^1], "secret", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertRefused(string sql, DatabaseKind dialect)
    {
        var r = Analyze(sql, dialect);
        Assert.False(r.IsValid, sql);
        Assert.NotNull(r.ErrorReason);
    }

    /// <summary>One valid statement with exactly these objects (comma-separated, in order).</summary>
    private static void AssertObjects(string sql, string expected, DatabaseKind dialect)
    {
        var r = Analyze(sql, dialect);
        Assert.True(r.IsValid, $"{sql} -> {r.Error}");
        Assert.Equal(expected, string.Join(",", Assert.Single(r.Statements).ReferencedObjects));
    }

    // ---- joins in parentheses, the same in the three servers ----

    [Theory]
    [InlineData("SELECT * FROM (secret JOIN b ON 1=1)", "secret,b")]
    [InlineData("SELECT * FROM ((secret JOIN b ON 1=1) JOIN c ON 1=1)", "secret,b,c")]
    [InlineData("SELECT * FROM (((secret JOIN b ON 1=1)) JOIN c ON 1=1)", "secret,b,c")]
    [InlineData("SELECT * FROM a, (secret CROSS JOIN b)", "a,secret,b")]
    [InlineData("SELECT * FROM (a CROSS JOIN b), secret", "a,secret,b")]
    [InlineData("SELECT * FROM a JOIN (secret JOIN c ON 1=1) ON 1=1", "a,secret,c")]
    [InlineData("SELECT * FROM a JOIN (b JOIN (secret JOIN c ON 1=1) ON 1=1) ON 1=1", "a,b,secret,c")]
    [InlineData("SELECT * FROM ((SELECT 1 AS x FROM a) q CROSS JOIN secret)", "a,secret")]
    [InlineData("SELECT * FROM (/* c */ secret -- d\n CROSS JOIN b)", "secret,b")]
    [InlineData("SELECT * FROM a WHERE EXISTS (SELECT 1 FROM (secret JOIN b ON 1=1))", "a,secret,b")]
    [InlineData("SELECT 1 FROM a UNION SELECT 1 FROM (secret CROSS JOIN b)", "a,secret,b")]
    [InlineData("SELECT * FROM (dbo.\"secret\" x CROSS JOIN b)", "dbo.secret,b")]
    public void Join_in_parentheses_lists_every_table(string sql, string expected)
    {
        foreach (var dialect in new[] { DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.Oracle })
        {
            var r = Analyze(sql, dialect);
            Assert.True(r.IsValid, r.Error);
            Assert.Equal(expected, string.Join(",", r.Statements[0].ReferencedObjects), ignoreCase: true);
        }
    }

    [Theory]
    [InlineData("MERGE INTO t USING (secret CROSS JOIN b) ON (1=0) WHEN MATCHED THEN DELETE", DatabaseKind.SqlServer)]
    [InlineData("MERGE INTO t USING (secret CROSS JOIN b) ON (1=0) WHEN MATCHED THEN DELETE", DatabaseKind.PostgreSql)]
    [InlineData("MERGE INTO t USING (secret CROSS JOIN b) ON (1=0) WHEN MATCHED THEN UPDATE SET t.a = 1", DatabaseKind.Oracle)]
    [InlineData("DELETE FROM t USING (secret CROSS JOIN b)", DatabaseKind.PostgreSql)]
    [InlineData("UPDATE t SET a = 1 FROM (secret CROSS JOIN b)", DatabaseKind.PostgreSql)]
    [InlineData("UPDATE t SET a = 1 FROM (secret CROSS JOIN b)", DatabaseKind.SqlServer)]
    [InlineData("UPDATE (secret JOIN b ON 1=1) SET a = 1", DatabaseKind.Oracle)]
    [InlineData("CREATE TABLE x AS SELECT * FROM (secret CROSS JOIN b)", DatabaseKind.Oracle)]
    [InlineData("CREATE VIEW x AS SELECT * FROM (secret CROSS JOIN b)", DatabaseKind.SqlServer)]
    [InlineData("DECLARE @x INT; SELECT * FROM (secret CROSS JOIN b)", DatabaseKind.SqlServer)]
    [InlineData("BEGIN FOR r IN (SELECT * FROM (secret CROSS JOIN b)) LOOP NULL; END LOOP; END;", DatabaseKind.Oracle)]
    public void Join_in_parentheses_in_a_write_or_block_is_listed(string sql, DatabaseKind dialect) => AssertListsSecret(sql, dialect);

    [Fact]
    public void Update_through_an_alias_inside_parentheses_names_the_table_written() =>
        AssertObjects("UPDATE x SET a = 1 FROM (dbo.T x CROSS JOIN b)", "dbo.T,b", DatabaseKind.SqlServer);

    // ---- CTE names hide a table only where the server uses the CTE ----

    [Theory]
    [InlineData("WITH a AS (SELECT * FROM secret), secret AS (SELECT 1 AS x) SELECT * FROM a")]
    [InlineData("WITH secret AS (SELECT 1 AS x) SELECT * FROM dbo.secret")]
    [InlineData("WITH secret AS (SELECT * FROM secret) SELECT * FROM secret")]
    [InlineData("WITH \"dbo.secret\" AS (SELECT 1 AS x) SELECT * FROM dbo.secret")]
    [InlineData("SELECT * FROM (WITH secret AS (SELECT 1 AS x) SELECT * FROM secret) d, secret")]
    [InlineData("SELECT * FROM secret WHERE 1 IN (WITH secret AS (SELECT 1 AS x) SELECT x FROM secret)")]
    [InlineData("WITH a AS (WITH secret AS (SELECT 1 AS x) SELECT * FROM secret) SELECT * FROM a, secret")]
    public void Cte_does_not_hide_the_table_outside_its_scope(string sql)
    {
        AssertListsSecret(sql, DatabaseKind.SqlServer);
        AssertListsSecret(sql, DatabaseKind.PostgreSql);
        AssertListsSecret(sql, DatabaseKind.Oracle);
    }

    [Theory]
    [InlineData("WITH secret AS (SELECT 1 x) SELECT * FROM secret SELECT * FROM secret", DatabaseKind.SqlServer)]
    [InlineData("WITH secret AS (SELECT 1 x) SELECT x FROM secret WHERE 1=1 (SELECT v FROM secret)", DatabaseKind.SqlServer)]
    [InlineData("WITH Secret AS (SELECT 1 x) SELECT * FROM secret", DatabaseKind.SqlServer)]
    [InlineData("WITH [dbo.secret] AS (SELECT * FROM b) DELETE FROM dbo.secret", DatabaseKind.SqlServer)]
    [InlineData("WITH secret AS (SELECT * FROM secret UNION ALL SELECT 1) SELECT * FROM secret", DatabaseKind.SqlServer)]
    [InlineData("WITH \"secret\" AS (SELECT 1 x FROM dual) SELECT * FROM secret", DatabaseKind.Oracle)]
    [InlineData("WITH secret AS (SELECT 1 x FROM dual) SELECT * FROM secret@lnk", DatabaseKind.Oracle)]
    [InlineData("WITH \"SECRET\" AS (SELECT 1) SELECT * FROM secret", DatabaseKind.PostgreSql)]
    [InlineData("INSERT INTO t WITH secret AS (SELECT 1 v) SELECT v FROM secret RETURNING (SELECT max(v) FROM secret)", DatabaseKind.PostgreSql)]
    [InlineData("INSERT INTO t WITH secret AS (SELECT 1 v) SELECT v FROM secret ON CONFLICT (id) DO UPDATE SET b = (SELECT v FROM secret)", DatabaseKind.PostgreSql)]
    public void Cte_does_not_hide_the_table_in_one_server(string sql, DatabaseKind dialect) => AssertListsSecret(sql, dialect);

    [Theory]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT * FROM c", "t")]
    [InlineData("WITH c AS (SELECT * FROM t), d AS (SELECT * FROM c JOIN u ON 1=1) SELECT * FROM d UNION ALL SELECT * FROM c", "t,u")]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT * FROM (c CROSS JOIN u) WHERE EXISTS (SELECT 1 FROM c x)", "t,u")]
    [InlineData("SELECT * FROM (WITH c AS (SELECT * FROM t) SELECT * FROM c) d", "t")]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT * FROM u WHERE a IN (SELECT a FROM c) AND b = (SELECT MAX(b) FROM c)", "t,u")]
    public void Ordinary_cte_is_not_listed(string sql, string expected)
    {
        foreach (var dialect in new[] { DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.Oracle })
        {
            var r = Analyze(sql, dialect);
            Assert.True(r.IsReadOnly, r.Error);
            Assert.Equal(expected, string.Join(",", r.Statements[0].ReferencedObjects), ignoreCase: true);
        }
    }

    [Theory]
    [InlineData("WITH r AS (SELECT id FROM t UNION ALL SELECT t.id FROM t JOIN r ON t.p = r.id) SELECT * FROM r", "t", DatabaseKind.SqlServer)]
    [InlineData("WITH c AS (SELECT * FROM t) INSERT INTO u SELECT * FROM c", "u,t", DatabaseKind.SqlServer)]
    [InlineData("WITH c AS (SELECT * FROM t) INSERT INTO u (a) (SELECT a FROM c)", "u,t", DatabaseKind.SqlServer)]
    [InlineData("WITH r (id) AS (SELECT id FROM t UNION ALL SELECT t.id FROM t JOIN r ON t.p = r.id) SELECT * FROM r", "T", DatabaseKind.Oracle)]
    [InlineData("INSERT INTO u WITH c AS (SELECT * FROM t) SELECT * FROM c", "U,T", DatabaseKind.Oracle)]
    [InlineData("INSERT INTO u WITH c AS (SELECT * FROM t) SELECT * FROM c ON CONFLICT DO NOTHING RETURNING id", "u,t", DatabaseKind.PostgreSql)]
    [InlineData("CREATE VIEW v AS WITH c AS (SELECT * FROM t) SELECT * FROM c", "V,T", DatabaseKind.Oracle)]
    [InlineData("WITH RECURSIVE r AS (SELECT id FROM t UNION SELECT t.id FROM t JOIN r ON t.p = r.id) SELECT * FROM r", "t", DatabaseKind.PostgreSql)]
    [InlineData("WITH RECURSIVE a AS (SELECT * FROM b), b AS (SELECT * FROM t) SELECT * FROM a", "t", DatabaseKind.PostgreSql)]
    [InlineData("WITH c AS (TABLE t) TABLE c", null, DatabaseKind.PostgreSql)]
    public void Cte_of_one_server_is_not_listed(string sql, string? expected, DatabaseKind dialect)
    {
        if (expected is null)
        {
            AssertRefused(sql, dialect); // TABLE as the main statement was never supported
            return;
        }

        AssertObjects(sql, expected, dialect);
    }

    // ---- words that are not reserved are aliases and columns, not the end of the list ----

    [Theory]
    [InlineData("SELECT * FROM b start, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b AS limit, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b minus, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b output, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b returning, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b window, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b do, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b JOIN c ON start = 1, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b JOIN c ON \u017Fet = 1, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM (SELECT * FROM b INNER MERGE JOIN c ON 1=1, secret) d", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b set, secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b values, secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b JOIN c ON b.order = 1, secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT delete FROM b, secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b JOIN c ON b.as JOIN secret ON true", DatabaseKind.PostgreSql)]
    [InlineData("SELECT b.as FROM (secret CROSS JOIN b)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT x.is distinct FROM (secret CROSS JOIN x)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT 1 rows FROM (secret CROSS JOIN b)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b merge, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b limit, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b JOIN c ON offset = 1, secret", DatabaseKind.Oracle)]
    public void Word_that_is_not_reserved_does_not_end_the_list(string sql, DatabaseKind dialect) => AssertListsSecret(sql, dialect);

    [Theory]
    [InlineData("SELECT * FROM start", "start", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM a CROSS JOIN limit", "a,limit", DatabaseKind.SqlServer)]
    [InlineData("UPDATE start SET a = 1 FROM b", "start,b", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM merge", "MERGE", DatabaseKind.Oracle)]
    public void Table_named_with_a_keyword_that_is_not_reserved_is_listed(string sql, string expected, DatabaseKind dialect) =>
        AssertObjects(sql, expected, dialect);

    // ---- names ----

    [Theory]
    [InlineData("SELECT * FROM vendas..secret", "vendas..secret")]
    [InlineData("SELECT * FROM vendas. .secret", "vendas..secret")]
    [InlineData("SELECT * FROM ..secret", "secret")]
    [InlineData("SELECT * FROM .secret", "secret")]
    [InlineData("SELECT * FROM b, .dbo.secret", "b,dbo.secret")]
    [InlineData("SELECT * FROM [secret ]", "secret")]
    [InlineData("INSERT INTO vendas..secret VALUES (1)", "vendas..secret")]
    [InlineData("UPDATE ..secret SET a = 1 FROM b", "secret,b")]
    [InlineData("SELECT * FROM [\uFF53ecret]", "\uFF53ecret,secret")]
    [InlineData("SELECT * FROM se\u0301c@x", "se\u0301c@x,s\u00E9c@x")]
    public void Sql_server_name_with_omitted_parts_or_other_spelling_is_read(string sql, string expected) =>
        AssertObjects(sql, expected, DatabaseKind.SqlServer);

    [Theory]
    [InlineData("SELECT * FROM srv...t")]
    [InlineData("SELECT * FROM srv.db..t")]
    [InlineData("SELECT * FROM srv..dbo.t")]
    public void Sql_server_linked_server_with_omitted_parts_is_remote(string sql) =>
        Assert.Contains(SqlPermission.RemoteObjects, Analyze(sql, DatabaseKind.SqlServer).RequiredPermissions);

    [Theory]
    [InlineData("SELECT * FROM ONLY (secret)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b, ONLY (public.secret) x", DatabaseKind.PostgreSql)]
    [InlineData("UPDATE ONLY (secret) SET a = 1 FROM b", DatabaseKind.PostgreSql)]
    [InlineData("DELETE FROM ONLY (secret) USING b", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (TABLE ONLY (secret)) x", DatabaseKind.PostgreSql)]
    [InlineData("SELECT 1 FROM b UNION TABLE secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM secret * , b", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b, LATERAL (SELECT * FROM (secret CROSS JOIN c)) l", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM CONTAINERS(secret)", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b PIVOT (MAX(x) FOR y IN (1, 2)), secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b PARTITION (p1) x, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b AS OF TIMESTAMP SYSDATE - 1 x, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM {oj secret LEFT OUTER JOIN b ON 1=1}", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM {oj {oj b LEFT OUTER JOIN c ON 1=1} LEFT OUTER JOIN secret ON 1=1}", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM CHANGETABLE(CHANGES dbo.secret, 0) x", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM CONTAINSTABLE(secret, *, 'x') x", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM PREDICT(MODEL = @m, DATA = dbo.secret AS d) WITH (s FLOAT) AS p", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM OPENDATASOURCE('p', 'x').db.dbo.secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b WITH (NOLOCK, INDEX(i)), secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b CROSS APPLY (secret CROSS JOIN c)", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b CROSS APPLY OPENJSON(b.j) WITH (a INT '$.a') j, secret", DatabaseKind.SqlServer)]
    [InlineData("IF 1 = 1 SELECT * FROM (secret CROSS JOIN b)", DatabaseKind.SqlServer)]
    [InlineData("BEGIN IF x THEN UPDATE secret SET a = 1; END IF; END;", DatabaseKind.Oracle)]
    [InlineData("BEGIN IF x THEN DELETE secret; END IF; END;", DatabaseKind.Oracle)]
    public void Table_in_a_less_common_from_is_listed(string sql, DatabaseKind dialect) => AssertListsSecret(sql, dialect);

    [Fact]
    public void Postgres_name_longer_than_the_server_keeps_is_cut_like_the_server_does()
    {
        string name = new('a', 63);
        AssertObjects($"SELECT * FROM {name}zzz", name, DatabaseKind.PostgreSql);
        AssertObjects($"SELECT * FROM \"{new string('a', 62)}\u00E9\"", new string('a', 62), DatabaseKind.PostgreSql);
    }

    // ---- text that the server splits in another way ----

    [Theory]
    [InlineData("SELECT * FROM b /* /* */ ' */ JOIN secret ON 1=1 -- '")]
    [InlineData("SELECT * FROM b --\r JOIN secret ON 1=1")]
    [InlineData("SELECT * FROM b JOIN c ON 1=0x1JOIN secret ON 1=1")]
    [InlineData("SELECT * FROM b JOIN c ON 1=1e0JOIN secret ON 1=1")]
    [InlineData("SELECT 1eFROM secret")]
    [InlineData("SELECT 1.FROM secret")]
    [InlineData("SELECT * FROM\u200Bsecret")]
    [InlineData("SELECT * FROM dbo.\u0001secret")]
    public void Sql_server_text_is_split_like_the_server_does(string sql) => AssertListsSecret(sql, DatabaseKind.SqlServer);

    [Theory]
    [InlineData(Escaped, DatabaseKind.PostgreSql)]
    [InlineData("SELECT 1e5FROM secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM b JOIN c ON 1=0x1JOIN secret ON true", DatabaseKind.PostgreSql)]
    [InlineData("SELECT 1fFROM secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b --\r, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM\u200Bsecret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM 'secret'", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b, @", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM () x", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM dbo.", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM (WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f() FROM dual)", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM CHANGETABLE(x) t", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b throw, secret", DatabaseKind.SqlServer)]
    public void What_cannot_be_read_for_sure_is_refused(string sql, DatabaseKind dialect) => AssertRefused(sql, dialect);

    [Theory]
    [InlineData(DatabaseKind.SqlServer)]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.Oracle)]
    [InlineData(DatabaseKind.MySql)]
    public void Very_deep_parentheses_are_refused_without_a_stack_overflow(DatabaseKind dialect) =>
        AssertRefused("SELECT * FROM " + new string('(', 60_000) + "secret" + new string(')', 60_000), dialect);

    [Fact]
    public void Very_deep_odbc_joins_do_not_overflow_the_stack() => AssertListsSecret(
        "SELECT * FROM " + string.Concat(Enumerable.Repeat("{oj ", 60_000)) + "secret", DatabaseKind.SqlServer);

    // ---- another statement right after, without ';' ----

    [Theory]
    [InlineData("SELECT 1 AS x WHERE 1=1 DBCC SHOW_STATISTICS('secret', s)")]
    [InlineData("INSERT INTO t VALUES (1) DBCC SHOW_STATISTICS('secret', s)")]
    [InlineData("SELECT 1 AS x WHERE 1=1 WAITFOR DELAY '00:01:00'")]
    [InlineData("SELECT 1 AS x WHERE 1=1 RECONFIGURE")]
    [InlineData("SELECT 1 AS x WHERE 1=1 SET ROWCOUNT 0")]
    public void Sql_server_statement_glued_to_a_query_is_refused(string sql) => AssertRefused(sql, DatabaseKind.SqlServer);

    [Theory]
    [InlineData("GRANT BACKUP DATABASE TO u")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("SELECT [open], [close], [set] FROM t")]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'c:\\a.txt', SINGLE_CLOB) x")]
    public void Sql_server_words_of_other_statements_in_their_place_are_accepted(string sql) =>
        Assert.True(Analyze(sql, DatabaseKind.SqlServer).IsValid);

    // ---- a write inside a FROM ----

    [Theory]
    [InlineData("INSERT INTO t SELECT v FROM (DELETE TOP (1) secret OUTPUT deleted.v) d", SqlPermission.Delete)]
    [InlineData("INSERT INTO t SELECT v FROM (UPDATE TOP (1) secret SET v = 1 OUTPUT deleted.v) d", SqlPermission.Update)]
    public void Sql_server_nested_write_needs_its_own_permission(string sql, SqlPermission permission)
    {
        AssertListsSecret(sql, DatabaseKind.SqlServer);
        var r = Analyze(sql, DatabaseKind.SqlServer);
        Assert.Equal(StatementKind.Execute, r.Statements[0].Kind);
        Assert.Equal(
            new[] { SqlPermission.Insert, permission, SqlPermission.ProceduralCode }.Order(),
            r.RequiredPermissions.Order());
    }

    // ---- ordinary SQL ----

    [Theory]
    [InlineData("SELECT * FROM a JOIN b USING (id, name) JOIN c USING (id)", "a,b,c", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM a JOIN b USING (id, name)", "A,B", DatabaseKind.Oracle)]
    [InlineData("SELECT EXTRACT(YEAR FROM (a - b)), SUBSTRING(c FROM 2 FOR 3), TRIM(BOTH FROM '  ') FROM t", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM t WHERE a IS DISTINCT FROM 1 AND b IS NOT DISTINCT FROM NULL AND c IS DISTINCT FROM (1)", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM t WHERE a IS DISTINCT FROM 1", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT TRIM('x' FROM 'xax'), 1END FROM t", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT EXTRACT(YEAR FROM SYSDATE), TRIM(LEADING '0' FROM '01') FROM t", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT NTH_VALUE(a, 2) FROM FIRST IGNORE NULLS OVER (ORDER BY b) FROM t", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM ROWS FROM (generate_series(1, 2), unnest(ARRAY[1])) r, t", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (VALUES (1), (2)) v(a)", "", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM (VALUES (1, 'a'), (2, 'b')) AS v(a, b) JOIN t ON t.a = v.a", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM ((SELECT a FROM t) UNION (SELECT a FROM u)) q", "t,u", DatabaseKind.PostgreSql)]
    [InlineData("SELECT apply FROM t", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM a JOIN b ON 1=1 OPTION (HASH JOIN, LOOP JOIN, MAXDOP 1)", "a,b", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM a INNER HASH JOIN b ON 1=1 OPTION (MERGE JOIN)", "a,b", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM ::fn_helpcollations()", "fn_helpcollations", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM t PIVOT (SUM(v) FOR m IN ([1], [2])) p ORDER BY a, b", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM t WINDOW w AS (ORDER BY a), z AS (ORDER BY b)", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM t START WITH a = 1 CONNECT BY PRIOR a = b ORDER SIBLINGS BY a, b", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM t ORDER BY a, b OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM t a, TABLE(a.itens) i, XMLTABLE('/a' PASSING a.x COLUMNS c NUMBER PATH 'c') x", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM t CROSS APPLY OPENJSON(t.j) j CROSS APPLY STRING_SPLIT(t.s, ',') s", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT EXTRACT(YEAR FROM (SELECT d FROM u)) FROM t", "u,t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM t WHERE id=1AND a=2OR b=3", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT 1.5e-3, 0xFF, 1_000, .5, 2. FROM t", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT 1.5e-3, 2.5f, 3d FROM t", "T", DatabaseKind.Oracle)]
    [InlineData("SELECT 'ação' AS descrição FROM município", "MUNICÍPIO", DatabaseKind.Oracle)]
    [InlineData("SELECT /* a /* b */ c */ 1 FROM t -- end\r\nWHERE a = 1", "t", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM t -- end\r\nWHERE a = 1", "T", DatabaseKind.Oracle)]
    [InlineData("BEGIN FOR i IN 1..10 LOOP NULL; END LOOP; END;", "", DatabaseKind.Oracle)]
    [InlineData("MERGE INTO t USING s ON (t.id = s.id) WHEN MATCHED THEN UPDATE SET t.a = NVL(s.a, 0) DELETE WHERE (t.a = 0) WHEN NOT MATCHED THEN INSERT (id) VALUES (s.id)", "T,S", DatabaseKind.Oracle)]
    [InlineData("INSERT INTO t (a, b) SELECT a, b FROM s ON CONFLICT (a) DO UPDATE SET b = 1, c = 2", "t,s", DatabaseKind.PostgreSql)]
    [InlineData("CREATE TABLE p1 PARTITION OF p FOR VALUES FROM (1, 2) TO (3, 4)", "p1", DatabaseKind.PostgreSql)]
    [InlineData("REVOKE SELECT ON TABLE t FROM GROUP readers", "t", DatabaseKind.PostgreSql)]
    [InlineData("SELECT left(a, 1), \"left\" FROM left('abc', 1) x", "left", DatabaseKind.PostgreSql)]
    public void Ordinary_sql_still_passes(string sql, string expected, DatabaseKind dialect) => AssertObjects(sql, expected, dialect);
}
