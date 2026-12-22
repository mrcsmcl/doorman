using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>The Console's "Formatar": only blanks between tokens change, comments and text stay, twice is the same as once.</summary>
public sealed class SqlFormatterTests
{
    [Fact]
    public void Main_clauses_start_a_line()
    {
        const string sql = "select a, b from clientes c inner join pedidos p on p.cliente = c.id where c.ativo = 1 and p.valor > 10 group by a, b having count(*) > 1 order by a";

        Assert.Equal(
            "select a, b\nfrom clientes c\ninner join pedidos p on p.cliente = c.id\nwhere c.ativo = 1 and p.valor > 10\ngroup by a, b\nhaving count(*) > 1\norder by a",
            SqlFormatter.Format(sql, DatabaseKind.Oracle));
    }

    [Fact]
    public void Subqueries_are_indented_and_function_arguments_left_alone()
    {
        const string sql = "SELECT X FROM (SELECT A AS X FROM T WHERE B = 1) S WHERE EXTRACT(YEAR FROM D) = 2026 AND ROW_NUMBER() OVER (PARTITION BY A ORDER BY B) = 1";

        Assert.Equal(
            "SELECT X\nFROM (SELECT A AS X\n    FROM T\n    WHERE B = 1) S\nWHERE EXTRACT(YEAR FROM D) = 2026 AND ROW_NUMBER() OVER (PARTITION BY A ORDER BY B) = 1",
            SqlFormatter.Format(sql, DatabaseKind.PostgreSql));
    }

    [Fact]
    public void Comments_strings_and_case_are_kept()
    {
        const string sql = "SELECT 'from   where' AS t, -- keep  me\n  [x  y]   FROM T /* a  b */ WHERE x = 1";

        var formatted = SqlFormatter.Format(sql, DatabaseKind.SqlServer);

        Assert.Equal("SELECT 'from   where' AS t, -- keep  me\n  [x  y]\nFROM T /* a  b */ WHERE x = 1", formatted);
    }

    [Fact]
    public void Update_set_and_insert_values_start_lines_and_delete_from_stays()
    {
        Assert.Equal(
            "UPDATE T\nSET A = 1\nWHERE B = 2",
            SqlFormatter.Format("UPDATE T SET A = 1 WHERE B = 2", DatabaseKind.SqlServer));
        Assert.Equal(
            "INSERT INTO T (A, B)\nVALUES (1, 2)",
            SqlFormatter.Format("INSERT INTO T (A, B) VALUES (1, 2)", DatabaseKind.PostgreSql));
        Assert.Equal(
            "DELETE FROM T\nWHERE A = 1",
            SqlFormatter.Format("DELETE FROM T WHERE A = 1", DatabaseKind.Oracle));
    }

    [Fact]
    public void Separators_and_procedural_blocks_are_not_touched()
    {
        const string oracle = "SELECT 1 FROM DUAL;\nBEGIN\n  UPDATE T   SET A = 1;\nEND;\n/\nSELECT 2   FROM DUAL";
        const string sqlServer = "SELECT 1   FROM T\nGO\nDECLARE @x INT   = 1\nSELECT @x   FROM T";

        Assert.Equal(
            "SELECT 1\nFROM DUAL;\nBEGIN\n  UPDATE T   SET A = 1;\nEND;\n/\nSELECT 2\nFROM DUAL",
            SqlFormatter.Format(oracle, DatabaseKind.Oracle));
        Assert.Equal(
            "SELECT 1\nFROM T\nGO\nDECLARE @x INT   = 1\nSELECT @x   FROM T",
            SqlFormatter.Format(sqlServer, DatabaseKind.SqlServer));
    }

    [Fact]
    public void Windows_line_endings_are_used_when_the_text_has_them()
    {
        Assert.Equal(
            "SELECT A\r\nFROM T\r\nWHERE B = 1",
            SqlFormatter.Format("SELECT A\r\n  FROM T WHERE B = 1", DatabaseKind.Oracle));
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle, "SELECT 'unterminated FROM T")]
    [InlineData(DatabaseKind.SqlServer, "")]
    [InlineData((DatabaseKind)99, "SELECT 1 FROM T")]
    [InlineData(DatabaseKind.MySql, "SELECT 1 /*! , 2 */ FROM T")]
    public void Unreadable_text_comes_back_unchanged(DatabaseKind dialect, string sql)
    {
        Assert.Same(sql, SqlFormatter.Format(sql, dialect));
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle, "select a,b from t1 left outer join t2 on t1.id=t2.id where x in (select y from z where w=1) union all select c,d from t3 minus select e,f from t4")]
    [InlineData(DatabaseKind.SqlServer, "SELECT TOP 10 A FROM T CROSS APPLY F(T.ID) X OUTER APPLY G(T.ID) Y ORDER BY A OFFSET 5 ROWS FETCH NEXT 5 ROWS ONLY")]
    [InlineData(DatabaseKind.PostgreSql, "WITH c AS (SELECT a FROM t) SELECT * FROM c WHERE a IS DISTINCT FROM 1 LIMIT 5 OFFSET 2 RETURNING a")]
    [InlineData(DatabaseKind.MySql, "select `a from`, \"x  from y\", 'it\\'s  from' from t where a = 5 - -1 # from  z\n order by a limit 5")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT $$ from  where $$, E'a\\'  b', \"Col  X\" FROM t")]
    public void Formatting_keeps_the_tokens_and_is_idempotent(DatabaseKind dialect, string sql)
    {
        var once = SqlFormatter.Format(sql, dialect);
        var twice = SqlFormatter.Format(once, dialect);

        Assert.Equal(once, twice);
        Assert.Equal(
            new SqlAnalyzer().Analyze(sql, dialect).Statements.Select(s => s.Kind),
            new SqlAnalyzer().Analyze(once, dialect).Statements.Select(s => s.Kind));
        Assert.Equal(Squeeze(sql), Squeeze(once));
    }

    private static string Squeeze(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
