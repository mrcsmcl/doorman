using Doorman.Core;
using Doorman.SqlAnalysis.Completion;

namespace Doorman.SqlAnalysis.Tests.Completion;

/// <summary>What only MySQL and MariaDB have.</summary>
public sealed partial class SqlDiagnosticsTests
{
    [Fact]
    public void MySql_syntax_is_marked_where_it_breaks()
    {
        static void Is(string sql, params (SqlProblemKind Kind, int Start, int End)[] expected) =>
            Assert.Equal(expected, Check(MySql, sql).Select(problem => (problem.Kind, problem.Start, problem.End)));

        Is("SELECT `abc FROM clientes", (SqlProblemKind.OpenIdentifier, 7, 8));
        Is("SELECT 'it\\'s FROM clientes", (SqlProblemKind.OpenString, 7, 8));
        Is("SELECT 'it's' FROM clientes", (SqlProblemKind.OpenString, 12, 13));
        Is("SELECT \"a\\\" FROM clientes", (SqlProblemKind.OpenString, 7, 8));
        Is("SELECT N'abc FROM clientes", (SqlProblemKind.OpenString, 7, 9));
        Is("SELECT 1 /*! abc", (SqlProblemKind.OpenComment, 9, 11));
        Is("SELECT (1; SELECT 2) ; SELECT (3)", (SqlProblemKind.OpenParenthesis, 7, 8), (SqlProblemKind.ExtraParenthesis, 19, 20));
        Is("SELECT \\ FROM clientes", (SqlProblemKind.UnexpectedCharacter, 7, 8));
        foreach (var sql in new[]
        {
            "SELECT 1 # it's (`", "SELECT 1 -- it's (`", "SELECT 5--3", "SELECT 'it\\'s', 'it''s', \"it's\", \"a\\\"b\"\"c\", '\\\\'", "SELECT `a``b`, `'`, `(`",
            "SELECT /*! STRAIGHT_JOIN */ 1", "SELECT /*+ MAX_EXECUTION_TIME(1) */ 1", "SELECT ``", "SELECT @a := 1", "SELECT 1.5e",
        })
        {
            Assert.True(Check(MySql, sql).Count == 0, sql);
        }
    }

    [Fact]
    public void MySql_tables_that_do_not_exist()
    {
        foreach (var sql in new[]
        {
            "SELECT * FROM `nada`", "UPDATE clientes c JOIN `nada` n ON 1 = 1 SET c.nome = 'x'", "UPDATE clientes, `nada` SET nome = 'x'",
            "DELETE c FROM clientes c JOIN `nada` n ON 1 = 1", "DELETE FROM c USING clientes c, `nada` n", "INSERT IGNORE INTO `nada` (id) VALUES (1)",
            "REPLACE INTO `nada` (id) VALUES (1)", "INSERT INTO `nada` SET id = 1", "SELECT * FROM clientes STRAIGHT_JOIN `nada`",
            "INSERT INTO `nada` (id) VALUES (1) ON DUPLICATE KEY UPDATE nome = VALUES(nome)", "SELECT * FROM clientes USE INDEX (ix), `nada`",
            "SELECT * FROM `nada` WHERE id = @from",
        })
        {
            Assert.Equal((sql, "`nada`"), (sql, string.Join('|', Unknown(MySql, sql))));
        }

        Assert.Equal(["`public`.`nada`"], Unknown(MySql, "SELECT * FROM `public`.`nada`"));
    }

    [Fact]
    public void MySql_no_false_alarms()
    {
        foreach (var sql in new[]
        {
            "SELECT 1 FROM DUAL", "SELECT * FROM information_schema.TABLES", "SELECT * FROM INFORMATION_SCHEMA.nada", "SELECT * FROM mysql.nada",
            "SELECT * FROM CLIENTES, Clientes, `CLIENTES`", "SELECT * FROM PUBLIC.clientes", "SELECT * FROM seq_1_to_10", "SELECT * FROM seq_1_to_10_step_2",
            "SELECT * FROM V_RESUMO", "CREATE TEMPORARY TABLE IF NOT EXISTS nada (id INT); SELECT * FROM nada", "RENAME TABLE clientes TO nada; SELECT * FROM nada",
            "USE outro; SELECT * FROM nada", "SELECT STRAIGHT_JOIN nome FROM clientes", "SELECT SQL_NO_CACHE nome FROM clientes",
            "DELETE c, p FROM clientes c JOIN pedidos p ON 1 = 1", "DELETE c.* FROM clientes PARTITION (p0) c", "DELETE FROM c USING clientes AS c", "DELETE QUICK FROM clientes",
            "DELETE LOW_PRIORITY IGNORE FROM clientes", "DELETE produtos FROM estoque.produtos JOIN clientes ON 1 = 1", "UPDATE LOW_PRIORITY IGNORE clientes SET id = 1",
            "INSERT HIGH_PRIORITY IGNORE clientes VALUES (1)", "INSERT INTO clientes (id) VALUES (1) AS novo ON DUPLICATE KEY UPDATE id = novo.id",
            "INSERT INTO clientes (id) SELECT id FROM pedidos ON DUPLICATE KEY UPDATE id = 1, nome = 'x'",
            "SELECT * FROM clientes USE INDEX FOR JOIN (nada) JOIN pedidos ON 1 = 1", "SELECT * FROM clientes FORCE INDEX (nada) LOCK IN SHARE MODE",
            "SELECT * FROM clientes WHERE id = @from AND nome = @@version", "SELECT c.from, c.join FROM clientes c",
            "SELECT * FROM JSON_TABLE('[1]', '$[*]' COLUMNS (x INT PATH '$')) AS nada", "SELECT EXTRACT(YEAR FROM nome), TRIM(BOTH 'x' FROM nome) FROM clientes",
            "SELECT REPLACE(nome, 'a', 'b'), INSERT(nome, 1, 1, 'x') FROM clientes", "SELECT * FROM (clientes, pedidos)", "SHOW COLUMNS FROM nada", "SHOW TABLES FROM nada",
            "DESCRIBE nada", "WITH RECURSIVE nada AS (SELECT 1 n UNION ALL SELECT n + 1 FROM nada) SELECT * FROM nada", "SELECT 'x' FROM clientes # FROM nada",
            "SELECT \"x FROM nada\" FROM clientes", "SELECT * FROM nada /*! USE INDEX (x) */", "SELECT /*+ x */ * FROM nada", "SELECT * FROM `` JOIN nada",
            "SELECT @a := 1 FROM nada", "CREATE PROCEDURE p() SELECT * FROM nada", "TABLE nada", "CALL monta_tmp(); SELECT * FROM nada",
            "RENAME TABLE clientes TO x, pedidos TO nada; SELECT * FROM nada", "SELECT * INTO OUTFILE 'x' FROM nada",
        })
        {
            Assert.True(Unknown(MySql, sql).Length == 0, sql);
        }
    }

    [Fact]
    public void MySql_a_long_unreadable_text_ends_quickly()
    {
        var text = string.Concat(Enumerable.Repeat("SELECT @a := 1;(;", 20_000));
        Assert.True(Check(MySql, text).Count <= SqlDiagnostics.MaxProblems);
        _ = SqlCompletion.Complete(text, text.Length, MySql, SqlCompletionTests.Shop(MySql));
    }
}
