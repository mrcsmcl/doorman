using Doorman.Core;
using Doorman.SqlAnalysis.Completion;

namespace Doorman.SqlAnalysis.Tests.Completion;

/// <summary>What is underlined and, above all, what is not.</summary>
public sealed partial class SqlDiagnosticsTests
{
    private const DatabaseKind Oracle = DatabaseKind.Oracle;
    private const DatabaseKind SqlServer = DatabaseKind.SqlServer;
    private const DatabaseKind Postgres = DatabaseKind.PostgreSql;
    private const DatabaseKind MySql = DatabaseKind.MySql;

    public static TheoryData<DatabaseKind> Kinds => [Oracle, SqlServer, Postgres, MySql];

    private static IReadOnlyList<SqlProblem> Check(DatabaseKind kind, string sql, bool skipWrites = false) =>
        SqlDiagnostics.Check(sql, kind, SqlCompletionTests.Shop(kind), skipWrites);

    private static string[] Unknown(DatabaseKind kind, string sql, bool skipWrites = false) =>
        Check(kind, sql, skipWrites).Where(problem => problem.Kind == SqlProblemKind.UnknownTable).Select(problem => sql[problem.Start..problem.End]).ToArray();

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Syntax_is_marked_where_it_breaks(DatabaseKind kind)
    {
        void Is(string sql, params (SqlProblemKind Kind, int Start)[] expected) =>
            Assert.Equal(expected, Check(kind, sql).Select(problem => (problem.Kind, problem.Start)));

        Is("SELECT 'abc", (SqlProblemKind.OpenString, 7));
        Is("SELECT (1 + 2 FROM clientes", (SqlProblemKind.OpenParenthesis, 7));
        Is("SELECT 1) FROM clientes", (SqlProblemKind.ExtraParenthesis, 8));
        Is("SELECT \"abc FROM clientes", (kind == MySql ? SqlProblemKind.OpenString : SqlProblemKind.OpenIdentifier, 7));
        Is("SELECT 1 /* abc", (SqlProblemKind.OpenComment, 9));
        Is("SELECT (1;\nSELECT (2)", (SqlProblemKind.OpenParenthesis, 7));
        Is("SELECT 1 FROM clientes WHERE (id = 1) AND nome = 'x''y' -- (");
        Is("");
    }

    [Fact]
    public void A_dollar_that_starts_nothing()
    {
        Assert.Equal(SqlProblemKind.UnexpectedCharacter, Assert.Single(Check(Postgres, "SELECT $ FROM clientes")).Kind);
        Assert.Equal(SqlProblemKind.OpenString, Assert.Single(Check(Postgres, "SELECT $$abc")).Kind);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Tables_that_do_not_exist(DatabaseKind kind)
    {
        Assert.Equal(["nada"], Unknown(kind, "SELECT * FROM nada"));
        Assert.Equal(["nada"], Unknown(kind, "SELECT * FROM clientes c JOIN nada n ON n.id = c.id"));
        Assert.Equal(["nada"], Unknown(kind, "SELECT * FROM clientes WHERE id IN (SELECT id FROM nada)"));
        Assert.Equal(["nada"], Unknown(kind, "INSERT INTO nada (id) VALUES (1)"));
        Assert.Equal(["nada"], Unknown(kind, "UPDATE nada SET id = 1"));
        Assert.Equal(["nada"], Unknown(kind, "DELETE FROM nada WHERE id = 1"));
        Assert.Equal(["nada", "nem_esta"], Unknown(kind, "SELECT * FROM nada; SELECT * FROM nem_esta;"));
        Assert.Equal(["nada"], Unknown(kind, "WITH a AS (SELECT * FROM nada) SELECT * FROM a"));
        var home = kind switch { Oracle => "VENDAS", SqlServer => "dbo", _ => "public" };
        Assert.Equal([home + ".nada"], Unknown(kind, $"SELECT * FROM {home}.nada"));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void No_false_alarms(DatabaseKind kind)
    {
        foreach (var sql in new[]
        {
            "SELECT * FROM clientes c JOIN PEDIDOS p ON p.cliente_id = c.id",
            "SELECT * FROM cli",
            "WITH nada AS (SELECT 1 x FROM clientes) SELECT * FROM nada",
            "WITH a AS (SELECT 1 x FROM clientes), b AS (SELECT * FROM a) SELECT * FROM b JOIN a ON 1 = 1",
            "SELECT * FROM (SELECT * FROM clientes) nada",
            "SELECT * FROM estoque.nada", // its names are not completely loaded
            "SELECT * FROM outro.nada",
            "SELECT * FROM servidor.banco.dbo.nada",
            "SELECT * FROM banco.dbo.nada",
            "SELECT * FROM funcao(1) f",
            "SELECT * FROM clientes c WHERE EXISTS (SELECT 1 FROM pedidos)",
            "CREATE TABLE nada (id int); SELECT * FROM nada",
            "CREATE VIEW nada AS SELECT * FROM nem_esta",
            "DROP TABLE nada",
            "SELECT 'x FROM nada' FROM clientes -- FROM nada",
            "INSERT INTO clientes (id) SELECT id FROM pedidos",
            "MERGE INTO clientes c USING pedidos p ON (c.id = p.id) WHEN MATCHED THEN UPDATE SET nome = 'x';",
            "SELECT * FROM (clientes c JOIN pedidos p ON c.id = p.id)",
        })
        {
            Assert.True(Unknown(kind, sql).Length == 0, sql);
        }
    }

    [Fact]
    public void No_false_alarms_in_the_ways_of_each_dialect()
    {
        (DatabaseKind, string)[] texts =
        [
            (Oracle, "SELECT * FROM dual"), (Oracle, "SELECT * FROM nada@remoto"), (Oracle, "SELECT * FROM v$session"),
            (Oracle, "SELECT * FROM all_tables"), (Oracle, "SELECT * FROM TABLE(lista(1))"), (Oracle, "BEGIN SELECT 1 INTO x FROM nada; END;"),
            (Oracle, "SELECT extract(YEAR FROM nome) FROM clientes"), (Oracle, "SELECT * FROM XMLTABLE('/a' PASSING x COLUMNS b NUMBER PATH 'b')"),
            (SqlServer, "SELECT * FROM #nada"), (SqlServer, "SELECT * FROM @nada"), (SqlServer, "SELECT * FROM sys.tables"),
            (SqlServer, "SELECT * FROM sysobjects"), (SqlServer, "UPDATE c SET nome = 'x' FROM clientes c"),
            (SqlServer, "DELETE c FROM clientes c"), (SqlServer, "SELECT * INTO nada FROM clientes; SELECT * FROM nada"),
            (SqlServer, "USE outro; SELECT * FROM nada"), (SqlServer, "SELECT * FROM banco..nada"),
            (SqlServer, "SELECT * FROM clientes c CROSS APPLY c.dados.nodes('/a') AS x(n)"), (SqlServer, "DECLARE @a int; SELECT * FROM nada"),
            (SqlServer, "SELECT * FROM clientes WITH (NOLOCK)"), (SqlServer, "SELECT * FROM OPENJSON('[]') WITH (id int)"),
            (Postgres, "SELECT * FROM pg_class"), (Postgres, "SELECT * FROM information_schema.tables"),
            (Postgres, "SELECT extract(year FROM nome) FROM clientes"), (Postgres, "SELECT * FROM clientes WHERE id IS DISTINCT FROM nome"),
            (Postgres, "SELECT trim(both ' ' FROM nome) FROM clientes"), (Postgres, "SELECT * FROM generate_series(1, 2) g"),
            (Postgres, "SELECT * FROM ROWS FROM (generate_series(1, 2)) g"), (Postgres, "SET search_path = outro; SELECT * FROM nada"),
            (Postgres, "SELECT substring(nome FROM 1 FOR 2) FROM ONLY clientes"), (Postgres, "SELECT * FROM (VALUES (1)) AS v (x)"),
            (Postgres, "DELETE FROM clientes USING pedidos p WHERE p.id = clientes.id"),
            (Postgres, "INSERT INTO clientes (id) VALUES (1) ON CONFLICT (id) DO UPDATE SET nome = excluded.nome"),
        ];
        foreach (var (kind, sql) in texts)
        {
            Assert.True(Unknown(kind, sql).Length == 0, sql);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Writes_are_left_alone_when_another_user_runs_them(DatabaseKind kind)
    {
        Assert.Empty(Unknown(kind, "DELETE FROM nada WHERE id = 1", skipWrites: true));
        Assert.Equal(["nada"], Unknown(kind, "SELECT * FROM nada", skipWrites: true));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Without_a_catalog_only_the_syntax_is_looked_at(DatabaseKind kind)
    {
        Assert.Empty(SqlDiagnostics.Check("SELECT * FROM nada", kind, null));
        Assert.Single(SqlDiagnostics.Check("SELECT (1 FROM nada", kind, null));
    }
}
