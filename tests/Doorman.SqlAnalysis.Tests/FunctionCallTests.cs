using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>
/// Oracle and SQL Server functions that reach a table, a file or the network by text: the statement is code. Ordinary
/// functions leave a SELECT a plain read.
/// </summary>
public sealed class FunctionCallTests
{
    private static SqlResult Analyze(string sql, DatabaseKind dialect) => new SqlAnalyzer().Analyze(sql, dialect);

    private static void AssertCode(string sql, DatabaseKind dialect)
    {
        var r = Analyze(sql, dialect);
        Assert.True(r.IsValid, $"{sql} -> {r.Error}");
        Assert.Equal(StatementKind.Execute, Assert.Single(r.Statements).Kind);
        Assert.Contains(SqlPermission.ProceduralCode, r.RequiredPermissions);
        Assert.False(r.IsReadOnly);
    }

    private static void AssertPlainRead(string sql, DatabaseKind dialect)
    {
        var r = Analyze(sql, dialect);
        Assert.True(r.IsReadOnly, $"{sql} -> {r.Error}");
        Assert.Empty(r.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT DBMS_XMLGEN.GETXML('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT dbms_xmlgen . getxmltype ( 'SELECT * FROM secret' ) FROM dual")]
    [InlineData("SELECT \"SYS\".\"DBMS_XMLGEN\".\"GETXML\"('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT sys./* c */dbms_xmlgen.getxml('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT EXTRACTVALUE(DBMS_XMLGEN.GETXMLTYPE('SELECT v FROM secret'), '/ROWSET/ROW/V') FROM dual")]
    [InlineData("SELECT * FROM t WHERE a IN (SELECT LENGTH(DBMS_XMLGEN.GETXML(:q)) FROM dual)")]
    [InlineData("WITH x AS (SELECT DBMS_XMLGEN.GETXML('SELECT * FROM secret') c FROM dual) SELECT * FROM x")]
    [InlineData("SELECT DBMS_XMLQUERY.GETXML('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT DBMS_SQL.EXECUTE(1) FROM dual")]
    [InlineData("SELECT DBMS_METADATA.GET_DDL('TABLE', 'SECRET') FROM dual")]
    [InlineData("SELECT DBMS_LOB.FILEEXISTS(f) FROM t")]
    [InlineData("SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY('SALES.SECRET', NULL, 'ALL', '1=1'))")]
    [InlineData("SELECT DBURITYPE('/SALES/SECRET').getclob() FROM dual")]
    [InlineData("SELECT SYS.DBURITYPE('/SALES/SECRET').getclob() FROM dual")]
    [InlineData("SELECT (NEW XDBURITYPE('/oradb/SALES/SECRET')).getxml() FROM dual")]
    [InlineData("SELECT URIFACTORY.GETURI('/oradb/SALES/SECRET') FROM dual")]
    [InlineData("SELECT HTTPURITYPE('http://example.com').getclob() FROM dual")]
    [InlineData("SELECT UTL_HTTP.REQUEST('http://example.com') FROM dual")]
    [InlineData("SELECT UTL_INADDR.GET_HOST_NAME('example.com') FROM dual")]
    [InlineData("SELECT XMLTYPE(BFILENAME('D', 'f.xml'), 871) FROM dual")]
    [InlineData("SELECT * FROM EXTERNAL ((a NUMBER) TYPE ORACLE_LOADER DEFAULT DIRECTORY d LOCATION ('f.csv'))")]
    [InlineData("SELECT * FROM t EXTERNAL MODIFY (LOCATION ('other.csv'))")]
    [InlineData("SELECT * FROM TABLE(OLAP_TABLE('X.Y DURATION SESSION', '', '', ''))")]
    [InlineData("SELECT app_pkg.run_text('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT sales.app_pkg.run_text(1) FROM dual")]
    [InlineData("SELECT run_text@lnk('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT app_pkg.run_text@lnk.world('SELECT * FROM secret') FROM dual")]
    [InlineData("SELECT * FROM my_macro(1)")]
    public void Oracle_functions_that_reach_data_by_text_are_code(string sql) => AssertCode(sql, DatabaseKind.Oracle);

    [Theory]
    [InlineData("SELECT XMLQUERY('fn:collection(\"oradb:/SALES/SECRET\")' RETURNING CONTENT) FROM dual")]
    [InlineData("SELECT XMLQUERY('for $i in collection (\"ora\" || \"db:/SALES/SECRET\") return $i' RETURNING CONTENT) FROM dual")]
    [InlineData("SELECT * FROM XMLTABLE(q'[collection(: c :)(\"oradb:/SALES/SECRET\")]' COLUMNS v VARCHAR2(9) PATH 'V')")]
    [InlineData("SELECT * FROM XMLTABLE(XMLNAMESPACES('u' AS \"p\"), 'fn:doc(\"/oradb/SALES/SECRET\")/ROWSET/ROW')")]
    [InlineData("SELECT * FROM t, XMLTABLE('/r' PASSING t.x COLUMNS v VARCHAR2(9) PATH 'fn:doc(\"/oradb/SALES/SECRET\")')")]
    [InlineData("SELECT XMLQUERY('ora:view(\"SALES\", \"SECRET\")' RETURNING CONTENT) FROM dual")]
    [InlineData("SELECT 1 FROM dual WHERE XMLEXISTS('doc(\"/a.xml\")/b')")]
    [InlineData("SELECT XMLQUERY(:q RETURNING CONTENT) FROM dual")]
    public void Oracle_xquery_that_reads_outside_is_code(string sql) => AssertCode(sql, DatabaseKind.Oracle);

    [Theory]
    [InlineData("SELECT UPPER(a), NVL(b, 0), TO_CHAR(d, 'YYYY'), SUBSTR(c, 1, 2) FROM t")]
    [InlineData("SELECT * FROM a, b WHERE a.id = b.id(+) AND b.x (+) = 1")]
    [InlineData("SELECT * FROM sales.a x JOIN sales.b y ON (x.id = y.id) WHERE x.id IN (1, 2)")]
    [InlineData("SELECT * FROM sales.a JOIN sales.b USING (id)")]
    [InlineData("SELECT DBMS_LOB.SUBSTR(t.c, 4000, 1), dbms_lob.getlength(c), SYS.DBMS_LOB.INSTR(c, 'x') FROM t")]
    [InlineData("SELECT UTL_RAW.CAST_TO_VARCHAR2(r), UTL_MATCH.EDIT_DISTANCE(a, b), DBMS_RANDOM.VALUE(1, 9), DBMS_RANDOM.VALUE FROM t")]
    [InlineData("SELECT DBMS_XMLGEN.CONVERT(a, 1) FROM t")]
    [InlineData("SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID FROM dual")]
    [InlineData("SELECT DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER() FROM dual")]
    [InlineData("SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY)")]
    [InlineData("SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY())")]
    [InlineData("SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY_CURSOR(NULL, NULL, 'ALLSTATS LAST'))")]
    [InlineData("SELECT * FROM t WHERE id IN (SELECT COLUMN_VALUE FROM TABLE(SYS.ODCIVARCHAR2LIST('a', 'b')))")]
    [InlineData("SELECT * FROM TABLE(SYS.DBMS_DEBUG_VC2COLL('a', 'b'))")]
    [InlineData("SELECT t.doc.getStringVal(), t.doc.extract('/a/b').getClobVal(), XMLTYPE(t.c).extract('/a') FROM t")]
    [InlineData("SELECT XMLTYPE(c), SYS.XMLTYPE(c), EXTRACTVALUE(x, '/doc/view') FROM t")]
    [InlineData("SELECT x.* FROM t, XMLTABLE('/doc/collection/view' PASSING t.x COLUMNS v VARCHAR2(9) PATH '@doc') x")]
    [InlineData("SELECT x.* FROM t, XMLTABLE(XMLNAMESPACES(DEFAULT 'http://example.com/a'), '/a' PASSING t.x COLUMNS v VARCHAR2(9) PATH 'text()') x")]
    [InlineData("SELECT XMLQUERY('$d/a[contains(., \"x\")]' PASSING t.x AS \"d\" RETURNING CONTENT) FROM t")]
    [InlineData("SELECT j.* FROM t, JSON_TABLE(t.j, '$' COLUMNS (a NUMBER PATH '$.a')) j")]
    [InlineData("SELECT t.j.itens.size() FROM t")]
    [InlineData("SELECT LISTAGG(t.a, ',') WITHIN GROUP (ORDER BY t.a), SUM(t.b) OVER (PARTITION BY t.c) FROM t")]
    [InlineData("SELECT my_function(t.id), my_other(1, 'a') FROM t")]
    [InlineData("SELECT * FROM TABLE(my_pipelined(1))")]
    [InlineData("SELECT app_pkg.current_user_id() FROM dual")]
    [InlineData("SELECT * FROM t PARTITION (p1) WHERE t.a BETWEEN (1) AND (2)")]
    [InlineData("SELECT SDO_GEOM.SDO_DISTANCE(a.g, MDSYS.SDO_GEOMETRY(2001, 8307, NULL, NULL, NULL), 1) FROM a")]
    public void Ordinary_oracle_reads_stay_reads(string sql) => AssertPlainRead(sql, DatabaseKind.Oracle);

    [Theory]
    [InlineData("INSERT INTO sales.t (a, b) VALUES (1, 2)", SqlPermission.Insert)]
    [InlineData("INSERT INTO t@lnk (a) VALUES (1)", SqlPermission.Insert)]
    [InlineData("INSERT ALL INTO sales.t (a) VALUES (x) INTO sales.u (b) VALUES (x) SELECT x FROM s", SqlPermission.Insert)]
    [InlineData("INSERT INTO sales.t (a) VALUES (1) LOG ERRORS INTO sales.err_t ('tag') REJECT LIMIT 1", SqlPermission.Insert)]
    [InlineData("UPDATE sales.t x SET (a, b) = (SELECT 1, 2 FROM dual)", SqlPermission.Update)]
    public void Oracle_writes_without_code_need_no_other_permission(string sql, SqlPermission permission)
    {
        var r = Analyze(sql, DatabaseKind.Oracle);

        Assert.True(r.IsValid, r.Error);
        Assert.Contains(permission, r.RequiredPermissions);
        Assert.DoesNotContain(SqlPermission.ProceduralCode, r.RequiredPermissions);
    }

    [Fact]
    public void Oracle_write_that_calls_code_keeps_its_kind_and_needs_both_permissions()
    {
        var r = Analyze("INSERT INTO t SELECT DBMS_XMLGEN.GETXML('SELECT * FROM secret') FROM dual", DatabaseKind.Oracle);

        Assert.Equal(StatementKind.Insert, Assert.Single(r.Statements).Kind);
        Assert.Equal([SqlPermission.Insert, SqlPermission.ProceduralCode], r.RequiredPermissions.Order());
    }

    [Theory]
    [InlineData("SELECT * FROM my_macro(secret)")]
    [InlineData("SELECT * FROM my_macro(sales.secret, COLUMNS(a, b))")]
    [InlineData("SELECT * FROM a, app_pkg.my_macro(10, tab => secret)")]
    [InlineData("SELECT * FROM a JOIN my_macro(\"SECRET\") m ON 1=1")]
    public void Oracle_table_given_to_a_function_in_from_is_listed(string sql)
    {
        AssertCode(sql, DatabaseKind.Oracle);
        Assert.Contains(
            Analyze(sql, DatabaseKind.Oracle).Statements[0].ReferencedObjects,
            name => name.Split('.')[^1] == "SECRET");
    }

    [Theory]
    [InlineData("SELECT range_high_key FROM sys.dm_db_stats_histogram(OBJECT_ID('secret'), 2)")]
    [InlineData("SELECT * FROM a CROSS APPLY [sys].[dm_db_stats_histogram] (a.o, a.s) h")]
    [InlineData("SELECT * FROM sys.fn_dblog(NULL, NULL)")]
    [InlineData("SELECT * FROM fn_dblog(NULL, NULL)")]
    [InlineData("SELECT * FROM sys.fn_xe_file_target_read_file('c:\\a*.xel', NULL, NULL, NULL)")]
    [InlineData("SELECT * FROM sys.fn_trace_gettable('c:\\a.trc', 1)")]
    [InlineData("SELECT * FROM sys.fn_get_audit_file('c:\\a*', NULL, NULL)")]
    [InlineData("SELECT * FROM sys.dm_os_enumerate_filesystem('c:\\', '*')")]
    [InlineData("SELECT * FROM sys.dm_exec_describe_first_result_set(N'SELECT * FROM secret', NULL, 0)")]
    public void Sql_server_functions_that_reach_data_by_text_or_number_are_code(string sql) => AssertCode(sql, DatabaseKind.SqlServer);

    [Theory]
    [InlineData("SELECT dbo.my_function(t.id), t.x.value('(/a)[1]', 'int'), OBJECT_ID('t') FROM t")]
    [InlineData("SELECT * FROM dbo.my_table_function(1) f JOIN sys.dm_db_index_physical_stats(1, 2, NULL, NULL, NULL) s ON 1=1")]
    [InlineData("SELECT fn_dblog, dm_os_file_exists FROM t")]
    public void Ordinary_sql_server_reads_stay_reads(string sql) => AssertPlainRead(sql, DatabaseKind.SqlServer);
}
