using System.Diagnostics;
using System.Text;

using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>PostgreSQL rules (docs/ROADMAP.md 3.14). Whatever cannot be classified with confidence must be refused.</summary>
public sealed class PostgreSqlAnalyzerTests
{
    private static SqlResult Pg(string sql) => SqlTestHelper.Postgres(sql);

    private static void AssertRefused(SqlResult r, string message)
    {
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Contains(message, r.Error);
    }

    // ---- plain reads and names ----

    [Fact]
    public void Plain_select_is_a_read_with_lower_cased_names()
    {
        var r = Pg("SELECT id, name FROM Sales.Customers WHERE id = 1");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Empty(r.RequiredPermissions);
        Assert.Equal(["sales.customers"], SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Quoted_identifiers_keep_their_case_and_hide_keywords()
    {
        var r = Pg("SELECT \"DROP TABLE t; --\" FROM \"Sales\".\"my;Table\"");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Equal(["Sales.my;Table"], SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Identifiers_may_contain_dollar_signs()
    {
        var r = Pg("SELECT a$b FROM t$1");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.Equal(["t$1"], SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("SELECT id::text, amount::numeric(10,2), '2024-01-01'::date FROM t")]
    [InlineData("SELECT x::pg_catalog.numeric(10,2), y::varchar(20)[] FROM t")]
    [InlineData("SELECT CAST(x AS varchar(10)), CAST(y AS character varying(5)) FROM t")]
    [InlineData("SELECT data->>'name', data @> '{\"a\":1}', tags && ARRAY['x'] FROM t")]
    public void Casts_and_operators_stay_reads(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly, r.Error);
    }

    [Fact]
    public void Only_and_lists_of_tables_are_all_referenced()
    {
        Assert.Equal(["parent"], SqlTestHelper.Refs(Pg("SELECT * FROM ONLY parent")));
        Assert.Equal(["a", "b"], SqlTestHelper.Refs(Pg("TRUNCATE a, b")));
        Assert.Equal(["a", "b"], SqlTestHelper.Refs(Pg("DROP TABLE IF EXISTS a, b CASCADE")));
        Assert.Equal(["t", "a", "b"], SqlTestHelper.Refs(Pg("DELETE FROM t USING a, b WHERE t.id = a.id AND a.id = b.id")));
        Assert.Equal(["t"], SqlTestHelper.Refs(Pg("GRANT SELECT ON TABLE t TO reader")));
    }

    // ---- strings, comments and statement boundaries ----

    [Theory]
    [InlineData("SELECT $$; DROP TABLE t; $$ AS x")]
    [InlineData("SELECT $tag$ $$ ; DELETE FROM t $tag$ AS x")]
    [InlineData("SELECT $a$ $A$ ; DROP TABLE t $a$")]
    [InlineData("SELECT 'it''s; DROP TABLE t'")]
    [InlineData("SELECT E'a\\'b; DROP TABLE t'")]
    [InlineData("SELECT E'a\\''\n'; DROP TABLE t; --'")]
    [InlineData("SELECT 1 /* outer /* inner */ ; DROP TABLE t */")]
    [InlineData("/* DELETE FROM t; */ SELECT 1")]
    [InlineData("SELECT 1; -- DROP TABLE t")]
    public void Strings_and_comments_hide_statements(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
    }

    [Theory]
    [InlineData("SELECT E'\\''; DROP TABLE t; --'")]
    [InlineData("SELECT '\\'; DROP TABLE t; --'")]
    [InlineData("SELECT E'a'\n'x\\'' ; DROP TABLE t; --'")]
    [InlineData("SELECT 1 -- note\r; DROP TABLE t")]
    public void Escapes_and_line_ends_are_read_as_the_server_reads_them(string sql)
    {
        var r = Pg(sql);
        Assert.True(r.IsValid, r.Error);
        Assert.Equal([StatementKind.Select, StatementKind.Ddl], SqlTestHelper.Kinds(r));
        Assert.Contains(SqlPermission.Ddl, r.RequiredPermissions);
        Assert.Contains(SqlPermission.MultipleStatements, r.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT $tag$ abc")]
    [InlineData("SELECT $$ abc")]
    [InlineData("SELECT $ FROM t")]
    [InlineData("SELECT E'abc")]
    [InlineData("SELECT 1 /* /* */ ; DROP TABLE t")]
    [InlineData("SELECT \"abc")]
    public void Unterminated_text_is_a_parse_error(string sql)
    {
        var r = Pg(sql);
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }

    [Theory]
    [InlineData("DEL/**/ETE FROM t")]
    [InlineData("SELECT * FROM t")]
    [InlineData("ſelect 1")]
    public void Words_are_split_only_where_the_server_splits_them(string sql)
    {
        Assert.False(Pg(sql).IsValid);
    }

    [Fact]
    public void Multiple_statements_need_their_permissions()
    {
        var reads = Pg("SELECT 1; SELECT 2");
        Assert.Equal([StatementKind.Select, StatementKind.Select], SqlTestHelper.Kinds(reads));
        Assert.Equal([SqlPermission.MultipleStatements], SqlTestHelper.Perms(reads));

        var writes = Pg("UPDATE t SET a = 1; DELETE FROM u");
        Assert.Equal([StatementKind.Update, StatementKind.Delete], SqlTestHelper.Kinds(writes));
        Assert.Equal(
            [SqlPermission.Update, SqlPermission.Delete, SqlPermission.MultipleStatements], SqlTestHelper.Perms(writes));

        var nested = Pg("SELECT 1 /* a /* ; */ b ; */ ; SELECT 2");
        Assert.Equal([StatementKind.Select, StatementKind.Select], SqlTestHelper.Kinds(nested));
    }

    [Fact]
    public void Comment_only_input_has_no_statement()
    {
        var r = Pg("-- nothing here\n/* nor /* here */ */");
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE id = $1")]
    [InlineData("SELECT $1::int, $2")]
    [InlineData("SELECT * FROM t WHERE a = @name AND b = @other")]
    public void Parameters_are_plain_values(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
    }

    // ---- code ----

    [Fact]
    public void Do_block_is_code()
    {
        var r = Pg("DO $$ BEGIN DELETE FROM t; END $$");
        SqlTestHelper.AssertSingle(r, StatementKind.ProceduralBlock);
        Assert.Equal([SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
        Assert.False(r.IsReadOnly);
    }

    [Fact]
    public void Call_is_code()
    {
        var r = Pg("CALL archive_orders(30)");
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal([SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("SELECT my_func(1)")]
    [InlineData("SELECT * FROM public.get_orders(5)")]
    [InlineData("SELECT \"Count\"(*) FROM t")]
    [InlineData("SELECT public.count(*) FROM t")]
    [InlineData("SELECT * FROM t WHERE id IN (SELECT f(x) FROM u)")]
    [InlineData("WITH c AS (SELECT my_func()) SELECT * FROM c")]
    [InlineData("SELECT pg_get_viewdef('v'::regclass)")]
    [InlineData("SELECT pg_terminate_backend(123)")]
    [InlineData("SELECT query_to_xml('DELETE FROM t RETURNING *', true, false, '')")]
    [InlineData("SELECT * FROM t a(x, y)")]
    public void Select_calling_a_function_that_is_not_a_known_built_in_is_code(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Contains(SqlPermission.ProceduralCode, r.RequiredPermissions);
        Assert.False(r.IsReadOnly);
    }

    [Theory]
    [InlineData("SELECT count(*), max(price), coalesce(a, b), lower(name), now(), to_char(d, 'YYYY') FROM t GROUP BY 1")]
    [InlineData("SELECT pg_catalog.count(*), \"lower\"(name) FROM t")]
    [InlineData("SELECT row_number() OVER (PARTITION BY a ORDER BY b) FROM t")]
    [InlineData("SELECT count(*) FILTER (WHERE a > 1) OVER w FROM t WINDOW w AS (ORDER BY a)")]
    [InlineData("SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY x) FROM t")]
    [InlineData("SELECT * FROM generate_series(1, 3) AS g(n)")]
    [InlineData("SELECT * FROM t WHERE id IN (1, 2) AND EXISTS (SELECT 1 FROM u WHERE u.id = t.id)")]
    [InlineData("SELECT ARRAY(SELECT 1), ROW(1, 2), x = ANY (ARRAY[1, 2]) FROM t")]
    [InlineData("SELECT * FROM a JOIN (SELECT 1 AS x) s ON (a.id = s.x) LEFT JOIN b USING (id)")]
    [InlineData("SELECT EXTRACT(YEAR FROM d), date_trunc('month', d), d AT TIME ZONE 'UTC' FROM t")]
    [InlineData("SELECT x FROM t GROUP BY GROUPING SETS ((a), (b)) ORDER BY (x)")]
    [InlineData("SELECT * FROM t TABLESAMPLE BERNOULLI (10) REPEATABLE (1) FETCH FIRST (5) ROWS ONLY")]
    [InlineData("SELECT * FROM JSON_TABLE(js, '$' COLUMNS (a int PATH '$.a')) AS jt")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT * FROM r")]
    [InlineData("WITH c AS MATERIALIZED (SELECT 1), d AS NOT MATERIALIZED (SELECT 2) SELECT * FROM c, d")]
    public void Known_built_ins_and_syntax_keep_a_select_a_read(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly, string.Join(",", r.RequiredPermissions));
    }

    [Fact]
    public void Writes_calling_unknown_functions_also_need_procedural_code()
    {
        var r = Pg("DELETE FROM t WHERE id = my_func()");
        SqlTestHelper.AssertSingle(r, StatementKind.Delete);
        Assert.Equal([SqlPermission.Delete, SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Plain_writes_need_only_their_permission()
    {
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(Pg("INSERT INTO t (a, b) VALUES (1, 2)")));
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(Pg("INSERT INTO s.t (a, b) VALUES (1, 2)")));
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(Pg("INSERT INTO \"S\".\"T\" (a) VALUES (1)")));
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(Pg("INSERT INTO s.t AS x (a) VALUES (1)")));
        Assert.Equal([SqlPermission.Update], SqlTestHelper.Perms(Pg("UPDATE t SET (a, b) = (1, 2) WHERE id = 1")));
        Assert.Equal(
            [SqlPermission.Merge],
            SqlTestHelper.Perms(Pg(
                "MERGE INTO t USING s ON t.id = s.id WHEN MATCHED THEN UPDATE SET a = s.a "
                + "WHEN NOT MATCHED THEN INSERT (id, a) VALUES (s.id, s.a)")));
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(Pg("INSERT INTO t VALUES (1) ON CONFLICT DO NOTHING")));
    }

    [Fact]
    public void On_conflict_do_update_also_needs_update()
    {
        var r = Pg("INSERT INTO t (id, a) VALUES (1, 2) ON CONFLICT (id) DO UPDATE SET a = EXCLUDED.a");
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal([SqlPermission.Insert, SqlPermission.Update], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Set_config_is_refused_like_set_role()
    {
        AssertRefused(Pg("SELECT set_config('role', 'admin', false)"), "set_config");
        AssertRefused(Pg("SELECT pg_catalog.set_config('search_path', 'x', true)"), "set_config");
    }

    // ---- data-modifying WITH ----

    [Fact]
    public void Data_modifying_cte_under_a_select_is_a_write_not_a_read()
    {
        var r = Pg("WITH d AS (DELETE FROM t WHERE id = 1 RETURNING *) SELECT * FROM d");
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal([SqlPermission.Delete, SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
        Assert.False(r.IsReadOnly);
        Assert.Equal(["t"], SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Data_modifying_cte_needs_every_write_it_does()
    {
        var r = Pg("WITH i AS (INSERT INTO log VALUES (1) RETURNING id) UPDATE t SET x = 1");
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal([SqlPermission.Insert, SqlPermission.Update, SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Nested_data_modifying_cte_is_also_found()
    {
        var r = Pg("WITH a AS (WITH b AS (UPDATE t SET x = 1 RETURNING *) SELECT * FROM b) SELECT * FROM a");
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Equal([SqlPermission.Update, SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Read_only_cte_before_a_write_keeps_the_write_kind()
    {
        var r = Pg("WITH c AS (SELECT 1 AS x) DELETE FROM t WHERE id IN (SELECT x FROM c)");
        SqlTestHelper.AssertSingle(r, StatementKind.Delete);
        Assert.Equal([SqlPermission.Delete], SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("WITH RECURSIVE r AS (SELECT 1) SEARCH DEPTH FIRST BY a SET o SELECT * FROM r")]
    [InlineData("WITH c AS (COPY t TO STDOUT) SELECT 1")]
    [InlineData("WITH c AS (SELECT 1) VALUES (1)")]
    public void With_that_is_not_understood_is_refused(string sql)
    {
        Assert.False(Pg(sql).IsValid);
    }

    // ---- locks, SELECT INTO, other databases ----

    [Theory]
    [InlineData("SELECT * FROM t FOR UPDATE")]
    [InlineData("SELECT * FROM t FOR NO KEY UPDATE SKIP LOCKED")]
    [InlineData("SELECT * FROM t FOR SHARE")]
    [InlineData("select * from t for key share")]
    [InlineData("SELECT * FROM (SELECT * FROM t FOR UPDATE) s")]
    public void For_update_and_share_are_row_locking(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.Statements[0].HasRowLocking);
        Assert.Equal([SqlPermission.RowLocking], SqlTestHelper.Perms(r));
        Assert.False(r.IsReadOnly);
    }

    [Fact]
    public void Advisory_locks_are_row_locking_and_code()
    {
        var r = Pg("SELECT pg_advisory_lock(42)");
        Assert.True(r.Statements[0].HasRowLocking);
        Assert.Equal([SqlPermission.ProceduralCode, SqlPermission.RowLocking], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Select_into_creates_a_table()
    {
        var r = Pg("SELECT * INTO new_t FROM t");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.Statements[0].IsSelectInto);
        Assert.Equal([SqlPermission.Ddl], SqlTestHelper.Perms(r));
        Assert.False(r.IsReadOnly);
        Assert.Equal(["new_t", "t"], SqlTestHelper.Refs(r));

        var temp = Pg("SELECT * INTO TEMP TABLE tmp FROM t");
        Assert.True(temp.Statements[0].IsSelectInto);
        Assert.Equal(["tmp", "t"], SqlTestHelper.Refs(temp));

        Assert.True(Pg("WITH c AS (SELECT 1) SELECT * INTO x FROM c").Statements[0].IsSelectInto);
        Assert.False(Pg("INSERT INTO t SELECT * FROM u").Statements[0].IsSelectInto);
    }

    [Fact]
    public void Dblink_reaches_another_database()
    {
        var r = Pg("SELECT * FROM dblink('host=x', 'SELECT 1') AS r(a int)");
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.True(r.Statements[0].UsesRemoteObjects);
        Assert.Equal([SqlPermission.ProceduralCode, SqlPermission.RemoteObjects], SqlTestHelper.Perms(r));

        var ctas = Pg("CREATE TABLE x AS SELECT * FROM dblink('h', 'select 1') AS r(a int)");
        SqlTestHelper.AssertSingle(ctas, StatementKind.Ddl);
        Assert.Equal([SqlPermission.Ddl, SqlPermission.RemoteObjects], SqlTestHelper.Perms(ctas));
    }

    [Theory]
    [InlineData("CREATE SERVER s FOREIGN DATA WRAPPER postgres_fdw OPTIONS (host 'x')")]
    [InlineData("CREATE FOREIGN TABLE ft (a int) SERVER s")]
    [InlineData("CREATE USER MAPPING FOR CURRENT_USER SERVER s OPTIONS (user 'u')")]
    [InlineData("IMPORT FOREIGN SCHEMA public FROM SERVER s INTO local")]
    [InlineData("CREATE EXTENSION IF NOT EXISTS dblink")]
    [InlineData("CREATE EXTENSION postgres_fdw")]
    [InlineData("ALTER SERVER s OPTIONS (SET host 'y')")]
    [InlineData("CREATE SUBSCRIPTION sub CONNECTION 'host=x' PUBLICATION p")]
    public void Foreign_data_ddl_reaches_another_database(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
        Assert.True(r.Statements[0].UsesRemoteObjects);
        Assert.Equal([SqlPermission.Ddl, SqlPermission.RemoteObjects], SqlTestHelper.Perms(r));
    }

    [Theory]
    [InlineData("CREATE TABLE t (a int REFERENCES u (id), CHECK (a > 0))")]
    [InlineData("CREATE EXTENSION pg_trgm")]
    [InlineData("CREATE FUNCTION dblink_like(a int) RETURNS int AS $$ SELECT dblink('x') $$ LANGUAGE sql")]
    [InlineData("CREATE INDEX i ON t USING btree (lower(name))")]
    public void Other_ddl_is_only_ddl(string sql)
    {
        var r = Pg(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
        Assert.Equal([SqlPermission.Ddl], SqlTestHelper.Perms(r));
    }

    [Fact]
    public void Sql_function_with_a_begin_atomic_body_is_refused()
    {
        Assert.False(Pg("CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END").IsValid);
    }

    // ---- refused statements ----

    [Theory]
    [InlineData("COPY t TO '/tmp/x'")]
    [InlineData("COPY t FROM PROGRAM 'cmd'")]
    [InlineData("COPY (SELECT 1) TO STDOUT")]
    public void Copy_is_refused(string sql)
    {
        AssertRefused(Pg(sql), "COPY is not supported.");
    }

    [Theory]
    [InlineData("SET ROLE admin", "SET ROLE is not supported.")]
    [InlineData("SET SESSION AUTHORIZATION admin", "SET SESSION AUTHORIZATION is not supported.")]
    [InlineData("RESET ROLE", "RESET ROLE is not supported.")]
    [InlineData("RESET SESSION AUTHORIZATION", "RESET SESSION AUTHORIZATION is not supported.")]
    [InlineData("SET search_path = evil", "SET SEARCH_PATH is not supported.")]
    [InlineData("SET LOCAL ROLE admin", "SET LOCAL is not supported.")]
    [InlineData("ALTER SYSTEM SET work_mem = '1GB'", "ALTER SYSTEM is not supported.")]
    public void Session_changes_are_refused(string sql, string message)
    {
        AssertRefused(Pg(sql), message);
        Assert.Equal(StatementKind.Other, Pg(sql).Statements[0].Kind);
    }

    [Theory]
    [InlineData("BEGIN")]
    [InlineData("START TRANSACTION")]
    [InlineData("COMMIT")]
    [InlineData("END")]
    [InlineData("ROLLBACK")]
    [InlineData("ABORT")]
    [InlineData("SAVEPOINT a")]
    [InlineData("RELEASE SAVEPOINT a")]
    [InlineData("PREPARE TRANSACTION 'x'")]
    [InlineData("SET TRANSACTION READ WRITE")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE")]
    public void Transaction_control_is_refused(string sql)
    {
        var r = Pg(sql);
        AssertRefused(r, "Doorman controls transactions");
        Assert.Equal(StatementKind.TransactionControl, r.Statements[0].Kind);
    }

    [Theory]
    [InlineData("SHOW search_path")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t")]
    [InlineData("VACUUM t")]
    [InlineData("ANALYZE t")]
    [InlineData("LISTEN ch")]
    [InlineData("NOTIFY ch")]
    [InlineData("LOCK TABLE t")]
    [InlineData("DECLARE c CURSOR FOR SELECT 1")]
    [InlineData("FETCH ALL FROM c")]
    [InlineData("PREPARE p AS SELECT 1")]
    [InlineData("EXECUTE p")]
    [InlineData("DISCARD ALL")]
    [InlineData("LOAD 'x'")]
    [InlineData("VALUES (1)")]
    [InlineData("TABLE t")]
    [InlineData("(SELECT 1)")]
    public void Anything_else_is_refused(string sql)
    {
        var r = Pg(sql);
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Equal(StatementKind.Other, r.Statements[0].Kind);
    }

    [Fact]
    public void One_refused_statement_refuses_the_whole_request()
    {
        var r = Pg("SELECT 1; SET ROLE admin; SELECT 2");
        Assert.False(r.IsValid);
        Assert.Contains("SET ROLE", r.Error);
    }

    // ---- robustness ----

    [Theory]
    [InlineData("$")]
    [InlineData("$$")]
    [InlineData("$a")]
    [InlineData("$a$")]
    [InlineData("E'")]
    [InlineData("E'\\")]
    [InlineData("/* /*")]
    [InlineData("'")]
    [InlineData("\"")]
    [InlineData("(")]
    [InlineData(")")]
    [InlineData("\0")]
    [InlineData("--\r")]
    public void Malformed_input_never_throws(string sql)
    {
        var r = Pg(sql);
        Assert.NotNull(r);
        Assert.False(r.IsReadOnly);
    }

    [Fact]
    public void Very_long_input_is_analyzed_quickly()
    {
        var builder = new StringBuilder(110_000);
        while (builder.Length < 100_000)
        {
            builder.Append("SELECT a.x, count(*) FROM s1.big a JOIN other b ON b.id = a.id WHERE a.n LIKE $$x;y$$ GROUP BY 1 -- c\n;\n");
        }

        var watch = Stopwatch.StartNew();
        var r = Pg(builder.ToString());
        watch.Stop();

        Assert.True(r.IsValid, r.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Took {watch.Elapsed}.");
    }
}
