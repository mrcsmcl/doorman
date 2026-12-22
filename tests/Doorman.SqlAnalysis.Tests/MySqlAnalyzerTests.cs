using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>MySQL and MariaDB rules (docs/ROADMAP.md 3.15). Whatever cannot be classified with confidence must be refused.</summary>
public sealed class MySqlAnalyzerTests
{
    private static SqlResult My(string sql) => SqlTestHelper.MySql(sql);

    private static void AssertRead(string sql, params string[] references)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Empty(r.RequiredPermissions);
        Assert.Equal(references, SqlTestHelper.Refs(r));
    }

    private static void AssertNotRun(string sql)
    {
        var r = My(sql);
        Assert.False(r.IsValid, sql);
        Assert.False(r.IsReadOnly);
    }

    // ---- lexer ----

    [Theory]
    [InlineData("SELECT id, name FROM Sales.Customers WHERE id = 1", "Sales.Customers")]
    [InlineData("SELECT `DROP TABLE t; #` FROM `Sales`.`my;Table`", "Sales.my;Table")]
    [InlineData("SELECT 1 FROM `a``b`", "a`b")]
    [InlineData("SELECT 1 FROM 2024_sales", "2024_sales")]
    [InlineData("SELECT 1 FROM db.2024", "db.2024")]
    [InlineData("SELECT 1 FROM t$1", "t$1")]
    [InlineData("SELECT 1.FROM t", "t")]
    [InlineData("SELECT .5e-3, 1.5e3, 0x1F, 0b01, x'1F', N'a' FROM t", "t")]
    [InlineData("SELECT t.from, t.join FROM t", "t")]
    [InlineData("SELECT 1 # ; DROP TABLE x\nFROM t", "t")]
    [InlineData("SELECT 1 -- ; DROP TABLE x\nFROM t", "t")]
    [InlineData("SELECT 1 /* ; DROP TABLE x /* */ FROM t", "t")]
    [InlineData("SELECT 5--3 FROM t", "t")]
    [InlineData("SELECT 'it\\'s; DROP TABLE x' FROM t", "t")]
    [InlineData("SELECT 'a''b', \"c\"\"d\", \"FROM x\" FROM t", "t")]
    [InlineData("SELECT 'c:\\\\' FROM t", "t")]
    [InlineData("SELECT @p, @@version FROM t", "t")]
    public void Text_is_read_as_the_server_reads_it(string sql, string table) => AssertRead(sql, table);

    [Fact]
    public void A_backslash_does_not_escape_inside_backticks()
    {
        var r = My("SELECT `a\\`; DELETE FROM t");
        Assert.Equal([StatementKind.Select, StatementKind.Delete], SqlTestHelper.Kinds(r));
    }

    [Fact]
    public void A_carriage_return_does_not_end_a_comment()
    {
        // The server reads the comment up to the line feed, so FROM t is not there.
        var r = My("SELECT 1 # c\rFROM t");
        Assert.Empty(SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Two_dashes_without_a_blank_are_not_a_comment()
    {
        var r = My("SELECT 1 --1; DELETE FROM t");
        Assert.Equal([StatementKind.Select, StatementKind.Delete], SqlTestHelper.Kinds(r));
    }

    [Theory]
    [InlineData("SELECT 1 /*! ; DROP TABLE t */")]
    [InlineData("SELECT /*!50000 a INTO OUTFILE 'x' */ FROM t")]
    [InlineData("SELECT /*M! SLEEP(5) */ 1")]
    [InlineData("SELECT /*!*/ 1")]
    [InlineData("SELECT /*+ SET_VAR(sql_mode='ANSI_QUOTES') */ 1")]
    [InlineData("SELECT 'a\\' FROM t")]
    [InlineData("SELECT \"a FROM t")]
    [InlineData("SELECT `a FROM t")]
    [InlineData("SELECT `` FROM t")]
    [InlineData("SELECT 1 /* FROM t")]
    [InlineData("SELECT 1 FROM t WHERE a = ?")]
    [InlineData("SELECT @a := 1")]
    [InlineData("SELECT $$x$$")]
    [InlineData("SELECT {fn NOW()}")]
    [InlineData("SELECT 1 \\G")]
    [InlineData("SELECT (1; DROP TABLE t)")]
    [InlineData("SELECT 1)")]
    [InlineData("SELECT 1e5x FROM t")]
    [InlineData("SELECT 1 --\u00A0x\n FROM t")]
    [InlineData("SELECT 1\u0000 FROM t")]
    [InlineData("SELECT 1\u0001 FROM t")]
    [InlineData("SELECT 1 FROM ban\u212A")]
    [InlineData("SELECT 1 FROM `ban\u212A`")]
    [InlineData("SELECT 1 FROM \u0130tens")]
    [InlineData("SELECT 1 FROM `a.b`")]
    [InlineData("SELECT @`a` FROM t")]
    [InlineData("")]
    [InlineData("# only a comment")]
    public void Text_that_could_be_read_another_way_is_refused(string sql) => AssertNotRun(sql);

    [Fact]
    public void A_non_breaking_space_is_part_of_the_name() => AssertRead("SELECT 1 FROM t\u00A0x", "t\u00A0x");

    // ---- statements refused ----

    [Theory]
    [InlineData("DELIMITER //")]
    [InlineData("LOAD DATA INFILE 'x' INTO TABLE t")]
    [InlineData("LOAD DATA LOCAL INFILE 'x' INTO TABLE t")]
    [InlineData("LOAD XML INFILE 'x' INTO TABLE t")]
    [InlineData("SELECT * FROM t INTO OUTFILE '/tmp/x'")]
    [InlineData("SELECT * INTO OUTFILE '/tmp/x' FROM t")]
    [InlineData("SELECT a INTO DUMPFILE '/tmp/x' FROM t")]
    [InlineData("SELECT a INTO @x FROM t")]
    [InlineData("SELECT * FROM (SELECT 1 INTO OUTFILE 'x') q")]
    [InlineData("HANDLER t OPEN")]
    [InlineData("HANDLER t READ FIRST")]
    [InlineData("SET sql_mode = 'ANSI_QUOTES'")]
    [InlineData("SET @a = 1")]
    [InlineData("SET PASSWORD = 'x'")]
    [InlineData("DO SLEEP(5)")]
    [InlineData("PREPARE s FROM 'DROP TABLE t'")]
    [InlineData("EXECUTE s")]
    [InlineData("DROP PREPARE s")]
    [InlineData("DEALLOCATE PREPARE s")]
    [InlineData("USE other")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t")]
    [InlineData("TABLE t")]
    [InlineData("VALUES ROW(1)")]
    [InlineData("(SELECT 1)")]
    [InlineData("FLUSH TABLES")]
    [InlineData("KILL 1")]
    [InlineData("INSTALL PLUGIN x SONAME 'x.so'")]
    [InlineData("CREATE FUNCTION f RETURNS STRING SONAME 'x.so'")]
    [InlineData("ALTER INSTANCE ROTATE INNODB MASTER KEY")]
    [InlineData("SHUTDOWN")]
    [InlineData("ANALYZE TABLE t")]
    [InlineData("IMPORT TABLE FROM 'x'")]
    [InlineData("CLONE LOCAL DATA DIRECTORY = 'x'")]
    [InlineData("SELECT * FROM t PROCEDURE ANALYSE(1)")]
    [InlineData("SELECT * FROM t FOR SYSTEM_TIME ALL")]
    [InlineData("SELECT NEXT VALUE FOR s")]
    [InlineData("INSERT INTO t TABLE secret")]
    [InlineData("SELECT * FROM a WHERE x IN (TABLE secret)")]
    [InlineData("DELETE FROM t RETURNING a")]
    [InlineData("INSERT INTO t VALUES (1) RETURNING a")]
    public void Statements_outside_the_rules_are_refused(string sql) => AssertNotRun(sql);

    [Theory]
    [InlineData("START TRANSACTION")]
    [InlineData("BEGIN")]
    [InlineData("COMMIT")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVEPOINT a")]
    [InlineData("RELEASE SAVEPOINT a")]
    [InlineData("XA START 'x'")]
    [InlineData("SET TRANSACTION READ WRITE")]
    [InlineData("SET SESSION TRANSACTION READ WRITE")]
    public void Transaction_control_is_refused(string sql)
    {
        var r = My(sql);
        Assert.Equal(BlockReason.StatementNotAllowed, r.ErrorReason);
        Assert.Equal([StatementKind.TransactionControl], SqlTestHelper.Kinds(r));
    }

    // ---- locks ----

    [Theory]
    [InlineData("SELECT * FROM t FOR UPDATE")]
    [InlineData("SELECT * FROM t WHERE a = 1 FOR UPDATE OF t SKIP LOCKED")]
    [InlineData("SELECT * FROM t FOR SHARE NOWAIT")]
    [InlineData("SELECT * FROM t LOCK IN SHARE MODE")]
    [InlineData("SELECT * FROM (SELECT * FROM t LOCK IN SHARE MODE) q")]
    public void Locking_reads_need_the_lock_permission(string sql)
    {
        var r = My(sql);
        Assert.True(r.IsValid, r.Error);
        Assert.Equal([SqlPermission.RowLocking], SqlTestHelper.Perms(r));
        Assert.Equal(["t"], SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("LOCK TABLES t WRITE")]
    [InlineData("LOCK TABLE t READ")]
    [InlineData("LOCK INSTANCE FOR BACKUP")]
    public void Lock_tables_is_a_lock_and_refused(string sql)
    {
        AssertNotRun(sql);
        Assert.Contains(SqlPermission.RowLocking, My(sql).RequiredPermissions);
    }

    // ---- functions ----

    [Theory]
    [InlineData("SELECT COUNT(*), SUM(a), GROUP_CONCAT(DISTINCT a ORDER BY b SEPARATOR ',') FROM t")]
    [InlineData("SELECT EXTRACT(YEAR FROM d), TRIM(LEADING 'x' FROM s), SUBSTRING(s FROM 2 FOR 3) FROM t")]
    [InlineData("SELECT IF(a, 1, 2), LEFT(s, 1), REPLACE(s, 'a', 'b'), INSERT(s, 1, 1, 'x'), CAST(a AS DATETIME(6)) FROM t")]
    [InlineData("SELECT DATE_ADD(d, INTERVAL 1 DAY), CONVERT(a, DECIMAL(10, 2)), CONVERT(s USING utf8mb4) FROM t")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY a ORDER BY b), SUM(a) OVER w FROM t WINDOW w AS (PARTITION BY a)")]
    [InlineData("SELECT * FROM t WHERE MATCH (a) AGAINST ('x' IN BOOLEAN MODE) AND (a, b) IN ((1, 2)) AND NOT (a = 1)")]
    [InlineData("SELECT * FROM t WHERE a = ANY (SELECT 1) AND EXISTS (SELECT 1) AND 1 MEMBER OF('[1]')")]
    [InlineData("SELECT doc->'$.a', doc->>'$.b', JSON_EXTRACT(doc, '$.a') FROM t")]
    [InlineData("SELECT a FROM t GROUP BY a WITH ROLLUP HAVING COUNT(*) > 1 ORDER BY a LIMIT 5 OFFSET 2")]
    [InlineData("SELECT STRAIGHT_JOIN SQL_NO_CACHE a FROM t")]
    [InlineData("SELECT * FROM t USE INDEX (i1) IGNORE INDEX FOR ORDER BY (i2)")]
    [InlineData("SELECT * FROM t PARTITION (p0, p1) AS x WHERE x.a = 1")]
    public void Built_in_functions_and_syntax_stay_reads(string sql) => AssertRead(sql, "t");

    [Theory]
    [InlineData("SELECT my_function(1)")]
    [InlineData("SELECT db.my_function(1)")]
    [InlineData("SELECT db.count(1)")]
    [InlineData("SELECT `count`(1)")]
    [InlineData("SELECT COUNT (1)")]
    [InlineData("SELECT LOAD_FILE('/etc/passwd')")]
    [InlineData("SELECT SLEEP(5)")]
    [InlineData("SELECT BENCHMARK(1000000, MD5('a'))")]
    [InlineData("SELECT MASTER_POS_WAIT('a', 1)")]
    [InlineData("SELECT WAIT_FOR_EXECUTED_GTID_SET('a')")]
    [InlineData("SELECT any(1)")]
    [InlineData("SELECT over(1)")]
    [InlineData("SELECT columns(1)")]
    [InlineData("SELECT datetime(1)")]
    [InlineData("SELECT NEXTVAL(s)")]
    [InlineData("SELECT SETVAL(s, 1)")]
    [InlineData("SELECT * FROM t ORDER BY sleep(1)")]
    [InlineData("WITH c AS (SELECT sleep(1) AS a) SELECT * FROM c")]
    public void Unknown_functions_make_a_select_code(string sql)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.False(r.IsReadOnly);
        Assert.Contains(SqlPermission.ProceduralCode, r.RequiredPermissions);
    }

    [Theory]
    [InlineData("SELECT GET_LOCK('a', 10)")]
    [InlineData("SELECT RELEASE_ALL_LOCKS()")]
    public void User_locks_are_code_and_a_lock(string sql) =>
        Assert.Equal([SqlPermission.ProceduralCode, SqlPermission.RowLocking], SqlTestHelper.Perms(My(sql)));

    [Fact]
    public void A_write_that_calls_unknown_code_also_needs_procedural_code()
    {
        var r = My("UPDATE t SET a = my_function(b)");
        SqlTestHelper.AssertSingle(r, StatementKind.Update);
        Assert.Equal([SqlPermission.Update, SqlPermission.ProceduralCode], SqlTestHelper.Perms(r));
    }

    // ---- tables of a read ----

    [Theory]
    [InlineData("SELECT * FROM a, b AS x, `c` y JOIN d ON d.i = y.i", "a,b,c,d")]
    [InlineData("SELECT * FROM a STRAIGHT_JOIN b", "a,b")]
    [InlineData("SELECT * FROM a NATURAL LEFT OUTER JOIN b CROSS JOIN c", "a,b,c")]
    [InlineData("SELECT * FROM (a, b) JOIN (c INNER JOIN d USING (i)) ON 1", "a,b,c,d")]
    [InlineData("SELECT * FROM ((a JOIN secret ON 1))", "a,secret")]
    [InlineData("SELECT * FROM a WHERE i IN (SELECT i FROM b JOIN c ON 1)", "a,b,c")]
    [InlineData("SELECT (SELECT MAX(i) FROM b) FROM a", "b,a")]
    [InlineData("SELECT * FROM (SELECT * FROM b) q, c", "b,c")]
    [InlineData("SELECT * FROM ((SELECT 1 FROM b) UNION (SELECT 2 FROM c)) q", "b,c")]
    [InlineData("SELECT * FROM a, LATERAL (SELECT * FROM b WHERE b.i = a.i) q (x, y)", "a,b")]
    [InlineData("SELECT * FROM a, JSON_TABLE(a.doc, '$[*]' COLUMNS (x INT PATH '$.x', y VARCHAR(20) PATH '$.y')) j, b", "a,b")]
    [InlineData("SELECT 1 FROM a UNION SELECT 2 FROM b EXCEPT SELECT 3 FROM c INTERSECT (SELECT 4 FROM d)", "a,b,c,d")]
    [InlineData("SELECT * FROM a FORCE INDEX FOR JOIN (i) JOIN b ON a.i = b.i AND (a.x = 1), c", "a,b,c")]
    [InlineData("SELECT 1 FROM DUAL", "")]
    [InlineData("SELECT 1 FROM db . t", "db.t")]
    public void Every_table_of_a_read_is_listed(string sql, string tables) =>
        AssertRead(sql, tables.Length == 0 ? [] : tables.Split(','));

    [Theory]
    [InlineData("SELECT * FROM a b c")]
    [InlineData("SELECT * FROM a.b.c")]
    [InlineData("SELECT * FROM @t")]
    [InlineData("SELECT * FROM a AS 'x', secret")]
    [InlineData("SELECT * FROM my_function(1)")]
    [InlineData("SELECT * FROM a, (secret")]
    [InlineData("SELECT * FROM a PARTITION p0, secret")]
    [InlineData("SELECT * FROM a USE INDEX FOR UPDATE (i), secret")]
    [InlineData("SELECT * FROM")]
    [InlineData("SELECT 1 JOIN secret")]
    public void A_table_list_that_is_not_understood_is_refused(string sql) => AssertNotRun(sql);

    // ---- WITH ----

    [Theory]
    [InlineData("WITH c AS (SELECT * FROM a) SELECT * FROM c", "a")]
    [InlineData("WITH RECURSIVE c (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 5) SELECT * FROM c", "")]
    [InlineData("WITH secret AS (SELECT * FROM secret) SELECT * FROM secret", "secret")]
    [InlineData("WITH c AS (SELECT 1), d AS (SELECT * FROM c) SELECT * FROM d JOIN b ON 1", "b")]
    [InlineData("WITH d AS (SELECT * FROM c), c AS (SELECT 1) SELECT * FROM d", "c")]
    [InlineData("SELECT * FROM (WITH c AS (SELECT 1) SELECT * FROM c) q, c", "c")]
    [InlineData("WITH c AS (SELECT 1) SELECT * FROM db.c", "db.c")]
    [InlineData("WITH c AS (SELECT 1) SELECT * FROM C", "C")]
    public void A_with_name_hides_a_table_only_where_it_is_visible(string sql, string tables) =>
        AssertRead(sql, tables.Length == 0 ? [] : tables.Split(','));

    [Theory]
    [InlineData("WITH c AS (DELETE FROM t) SELECT 1")]
    [InlineData("WITH c AS (SELECT 1)")]
    [InlineData("WITH c AS (SELECT 1) INSERT INTO t SELECT * FROM c")]
    [InlineData("WITH c SELECT 1")]
    [InlineData("WITH c AS (SELECT 1) UPDATE c SET a = 1")]
    [InlineData("WITH c AS (SELECT * FROM t) DELETE FROM c")]
    public void A_with_that_is_not_a_query_or_is_written_is_refused(string sql) => AssertNotRun(sql);

    // ---- writes ----

    [Theory]
    [InlineData("INSERT INTO t (a, b) VALUES (1, 2)", "t")]
    [InlineData("INSERT t VALUES (1)", "t")]
    [InlineData("INSERT LOW_PRIORITY IGNORE INTO db.t VALUE (1)", "db.t")]
    [InlineData("INSERT INTO t SET a = 1", "t")]
    [InlineData("INSERT INTO t () VALUES ()", "t")]
    [InlineData("INSERT INTO t PARTITION (p0) (a) SELECT a FROM b JOIN c ON 1", "t,b,c")]
    [InlineData("INSERT INTO t (SELECT * FROM b)", "t,b")]
    [InlineData("INSERT INTO t WITH x AS (SELECT * FROM b) SELECT * FROM x", "t,b")]
    [InlineData("INSERT INTO t WITH t AS (SELECT 1) SELECT * FROM t", "t")]
    public void Insert_lists_its_table_first(string sql, string tables)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal([SqlPermission.Insert], SqlTestHelper.Perms(r));
        Assert.Equal(tables.Split(','), SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("INSERT INTO t (a) VALUES (1) ON DUPLICATE KEY UPDATE a = VALUES(a)", "t")]
    [InlineData("INSERT INTO t (a) VALUES (1) AS n (x) ON DUPLICATE KEY UPDATE a = n.x", "t")]
    [InlineData("INSERT INTO t SELECT a FROM b ON DUPLICATE KEY UPDATE a = 1", "t,b")]
    public void On_duplicate_key_update_also_needs_update(string sql, string tables)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal([SqlPermission.Insert, SqlPermission.Update], SqlTestHelper.Perms(r));
        Assert.Equal(tables.Split(','), SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("REPLACE INTO t VALUES (1)")]
    [InlineData("REPLACE LOW_PRIORITY t SET a = 1")]
    public void Replace_also_needs_delete(string sql)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Insert);
        Assert.Equal([SqlPermission.Insert, SqlPermission.Delete], SqlTestHelper.Perms(r));
        Assert.Equal(["t"], SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("UPDATE t SET a = 1 WHERE b = 2 ORDER BY c LIMIT 1", "t")]
    [InlineData("UPDATE LOW_PRIORITY IGNORE t AS x SET x.a = 1", "t")]
    [InlineData("UPDATE a, b SET a.x = b.x WHERE a.i = b.i", "a,b")]
    [InlineData("UPDATE a JOIN secret ON a.i = secret.i SET secret.x = 1", "a,secret")]
    [InlineData("UPDATE a, (SELECT * FROM c) q SET a.x = q.x", "a,c")]
    [InlineData("WITH c AS (SELECT * FROM b) UPDATE t JOIN c ON 1 SET t.a = 1", "b,t")]
    public void Update_lists_every_table(string sql, string tables)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Update);
        Assert.Equal([SqlPermission.Update], SqlTestHelper.Perms(r));
        Assert.Equal(tables.Split(','), SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("DELETE FROM t WHERE a = 1 ORDER BY b LIMIT 1", "t")]
    [InlineData("DELETE LOW_PRIORITY QUICK IGNORE FROM db.t x WHERE x.a = 1", "db.t")]
    [InlineData("DELETE x FROM a JOIN secret x ON 1", "secret,a")]
    [InlineData("DELETE a, b.* FROM a INNER JOIN b INNER JOIN c", "a,b,c")]
    [InlineData("DELETE FROM b, c USING a JOIN b JOIN c", "b,c,a")]
    [InlineData("DELETE t FROM db.t WHERE a = 1", "db.t")]
    [InlineData("DELETE FROM t WHERE i IN (SELECT i FROM b)", "t,b")]
    public void Delete_lists_the_written_tables_first(string sql, string tables)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Delete);
        Assert.Equal([SqlPermission.Delete], SqlTestHelper.Perms(r));
        Assert.Equal(tables.Split(','), SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("DELETE z FROM a JOIN b")]
    [InlineData("DELETE q FROM a, (SELECT 1) q")]
    [InlineData("DELETE FROM a, b")]
    [InlineData("DELETE t")]
    [InlineData("UPDATE t")]
    [InlineData("UPDATE (SELECT 1) q SET a = 1")]
    [InlineData("UPDATE t SET a = 1 INTO OUTFILE 'x'")]
    [InlineData("UPDATE t SET a = 1 ON DUPLICATE KEY UPDATE a = 1")]
    [InlineData("INSERT INTO t")]
    [InlineData("INSERT INTO t VALUES")]
    [InlineData("INSERT INTO VALUES (1)")]
    [InlineData("INSERT INTO t SELECT 1 INTO OUTFILE 'x'")]
    [InlineData("REPLACE INTO db.x.t VALUES (1)")]
    public void A_write_whose_table_is_not_clear_is_refused(string sql) => AssertNotRun(sql);

    [Theory]
    [InlineData("CALL p(1, 2)")]
    [InlineData("CALL db.p")]
    public void Call_is_code(string sql)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Execute);
        Assert.Contains(SqlPermission.ProceduralCode, r.RequiredPermissions);
    }

    [Fact]
    public void Several_statements_are_split_at_semicolons()
    {
        var r = My("SELECT ';' FROM a; # x ; y\nDELETE FROM b;");
        Assert.True(r.IsValid, r.Error);
        Assert.Equal([StatementKind.Select, StatementKind.Delete], SqlTestHelper.Kinds(r));
        Assert.Contains(SqlPermission.MultipleStatements, r.RequiredPermissions);
    }

    // ---- DDL ----

    [Theory]
    [InlineData("CREATE TABLE t (id INT AUTO_INCREMENT PRIMARY KEY, a VARCHAR(10) DEFAULT 'x') ENGINE = InnoDB", "t")]
    [InlineData("CREATE TEMPORARY TABLE IF NOT EXISTS db.t LIKE b", "db.t,b")]
    [InlineData("CREATE TABLE t (LIKE b)", "t,b")]
    [InlineData("CREATE TABLE t (i INT, FOREIGN KEY (i) REFERENCES b (i) ON DELETE CASCADE ON UPDATE CASCADE)", "t,b")]
    [InlineData("CREATE TABLE t AS SELECT * FROM a JOIN b ON 1", "t,a,b")]
    [InlineData("CREATE TABLE t REPLACE SELECT * FROM a", "t,a")]
    [InlineData("CREATE TABLE t (d TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP)", "t")]
    [InlineData("CREATE OR REPLACE ALGORITHM = MERGE DEFINER = `root`@`localhost` SQL SECURITY INVOKER VIEW v (x) AS SELECT a FROM b WITH CHECK OPTION", "v,b")]
    [InlineData("CREATE VIEW v AS WITH c AS (SELECT * FROM b) SELECT * FROM c", "v,b")]
    [InlineData("CREATE UNIQUE INDEX i ON t (a)", "t")]
    [InlineData("DROP INDEX i ON t", "t")]
    [InlineData("DROP TABLE IF EXISTS a, db.b CASCADE", "a,db.b")]
    [InlineData("DROP VIEW a, b", "a,b")]
    [InlineData("TRUNCATE TABLE t", "t")]
    [InlineData("TRUNCATE t", "t")]
    [InlineData("ALTER TABLE t ADD COLUMN a INT, DROP COLUMN b, RENAME COLUMN c TO d", "t")]
    [InlineData("ALTER TABLE t RENAME TO u", "t,u")]
    [InlineData("ALTER TABLE t RENAME u", "t,u")]
    [InlineData("ALTER TABLE t EXCHANGE PARTITION p WITH TABLE u", "t,u")]
    [InlineData("RENAME TABLE a TO b, c TO d", "a,b,c,d")]
    [InlineData("GRANT SELECT (a), INSERT ON db.t TO 'u'@'%'", "db.t")]
    [InlineData("GRANT ALL ON db.* TO u@localhost", "db.*")]
    [InlineData("REVOKE SELECT ON TABLE t FROM u", "t")]
    [InlineData("GRANT r1 TO u", "")]
    [InlineData("DROP DATABASE db", "db.*")]
    [InlineData("CREATE TRIGGER g BEFORE INSERT ON a FOR EACH ROW INSERT INTO b VALUES (1)", "a,b")]
    [InlineData("CREATE PROCEDURE p () UPDATE a, b SET a.x = 1", "a,b")]
    [InlineData("CREATE EVENT e ON SCHEDULE EVERY 1 DAY DO DELETE FROM a WHERE x = 1", "a")]
    [InlineData("DROP TRIGGER g", "")]
    [InlineData("DROP USER 'u'@'h'", "")]
    public void Ddl_lists_the_tables_it_names(string sql, string tables)
    {
        var r = My(sql);
        SqlTestHelper.AssertSingle(r, StatementKind.Ddl);
        Assert.Equal([SqlPermission.Ddl], SqlTestHelper.Perms(r));
        Assert.Equal(tables.Length == 0 ? [] : tables.Split(','), SqlTestHelper.Refs(r));
    }

    [Theory]
    [InlineData("CREATE SERVER s FOREIGN DATA WRAPPER mysql OPTIONS (HOST 'h')")]
    [InlineData("CREATE TABLE t (a INT) ENGINE=FEDERATED CONNECTION='mysql://h/db/t'")]
    [InlineData("CREATE TABLE t (a INT) ENGINE = 'federated'")]
    public void Ddl_that_reaches_another_server_is_remote(string sql) =>
        Assert.Equal([SqlPermission.Ddl, SqlPermission.RemoteObjects], SqlTestHelper.Perms(My(sql)));

    [Theory]
    [InlineData("CREATE PROCEDURE p () BEGIN DELETE FROM t; END")]
    [InlineData("CREATE PROCEDURE p () BEGIN END")]
    [InlineData("CREATE TABLE t SELECT 1 INTO OUTFILE 'x'")]
    [InlineData("ALTER TABLE t UNION = (a, b)")]
    [InlineData("CREATE SOMETHING x")]
    [InlineData("DROP TABLE")]
    [InlineData("CREATE VIEW v AS SELECT * FROM a b c")]
    public void Ddl_that_is_not_understood_is_refused(string sql) => AssertNotRun(sql);

    // ---- the Console's readers ----

    [Fact]
    public void The_select_source_of_a_plain_read_keeps_the_table_as_written()
    {
        var source = SelectSourceReader.Read("SELECT SQL_NO_CACHE `i``d`, name AS n FROM `db`.`t` x WHERE a = 1 LIMIT 5", DatabaseKind.MySql);
        Assert.True(source.IsSingleTable);
        Assert.Equal("`db`.`t`", source.Table);
        Assert.Equal(["i`d", "name"], source.Items.Select(item => item.Column));
    }

    [Theory]
    [InlineData("SELECT * FROM a STRAIGHT_JOIN b")]
    [InlineData("SELECT * FROM a, b")]
    [InlineData("SELECT GROUP_CONCAT(a) FROM t")]
    [InlineData("SELECT * FROM t LOCK IN SHARE MODE")]
    public void Other_reads_are_not_editable(string sql) =>
        Assert.False(SelectSourceReader.Read(sql, DatabaseKind.MySql).IsSingleTable);

    [Fact]
    public void The_locator_splits_statements_like_the_analyzer() =>
        Assert.Equal(2, StatementLocator.Split("SELECT `a;b` # ;\n; SELECT 'x\\';'", DatabaseKind.MySql).Count);

    /// <summary>Mutated text never throws and never becomes a read with an unread executable comment.</summary>
    [Fact]
    public void Random_text_never_throws()
    {
        string[] parts =
        [
            "SELECT ", "* ", "FROM ", "t ", "JOIN ", "(", ")", ", ", "`x`", "'a\\'", "\"", "/*", "*/", "/*!", "#", "\n", "-- ", "--", ";",
            "DELETE ", "UPDATE ", "SET ", "INTO ", "OUTFILE ", "WITH ", "AS ", "UNION ", "FOR ", "1e", "@", ".", "ON ", "USING ", "INSERT ",
        ];
        var random = new Random(3150);
        for (int i = 0; i < 20000; i++)
        {
            string sql = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => parts[random.Next(parts.Length)]));
            var r = My(sql);
            if (r.IsReadOnly)
            {
                Assert.DoesNotContain("OUTFILE", r.Statements[0].ReferencedObjects);
                Assert.All(r.Statements, s => Assert.Equal(StatementKind.Select, s.Kind));
            }
        }
    }
}
