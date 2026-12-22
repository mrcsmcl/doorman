using System.Diagnostics;
using Doorman.Core;
using Doorman.SqlAnalysis.Completion;

namespace Doorman.SqlAnalysis.Tests.Completion;

/// <summary>What is suggested at the cursor, written as '|' in the texts.</summary>
public sealed partial class SqlCompletionTests
{
    private const DatabaseKind Oracle = DatabaseKind.Oracle;
    private const DatabaseKind SqlServer = DatabaseKind.SqlServer;
    private const DatabaseKind Postgres = DatabaseKind.PostgreSql;
    private const DatabaseKind MySql = DatabaseKind.MySql;

    public static TheoryData<DatabaseKind> Kinds => [Oracle, SqlServer, Postgres, MySql];

    /// <summary>The same small shop in the way each dialect stores names.</summary>
    internal static SqlCatalog Shop(DatabaseKind kind, bool loaded = true)
    {
        string N(string name) => kind == Oracle ? name.ToUpperInvariant() : name;
        var home = kind switch { Oracle => "VENDAS", SqlServer => "dbo", _ => "public" };
        var clientes = new SqlRelation(home, N("clientes"), SqlRelationKind.Table);
        var pedidos = new SqlRelation(home, N("pedidos"), SqlRelationKind.Table);
        var itens = new SqlRelation(home, N("itens_pedido"), SqlRelationKind.Table);
        var resumo = new SqlRelation(home, N("v_resumo"), SqlRelationKind.View);
        var odd = new SqlRelation(home, "Tabela Estranha", SqlRelationKind.Table);
        var synonym = new SqlRelation(home, N("cli"), SqlRelationKind.Synonym, home, N("clientes"));
        var other = new SqlRelation(N("estoque"), N("produtos"), SqlRelationKind.Table);
        if (loaded)
        {
            clientes.Shape = new SqlTableShape([new(N("id"), "int", true), new(N("nome"), "varchar"), new(N("cpf"), "varchar")], []);
            pedidos.Shape = new SqlTableShape(
                [new(N("id"), "int", true), new(N("cliente_id"), "int"), new(N("total"), "numeric")],
                [new([N("cliente_id")], home, N("clientes"), [N("id")])]);
            itens.Shape = new SqlTableShape(
                [new(N("pedido_id"), "int", true), new(N("produto_id"), "int")],
                [new([N("pedido_id")], home, N("pedidos"), [N("id")]), new([N("produto_id")], N("estoque"), N("produtos"), [N("id")])]);
            resumo.Shape = new SqlTableShape([new(N("mes"), "int"), new(N("valor"), "numeric")], []);
            odd.Shape = new SqlTableShape([new("Coluna Um", "int"), new("order", "int")], []);
            other.Shape = new SqlTableShape([new(N("id"), "int", true), new(N("descricao"), "varchar")], []);
        }

        return new SqlCatalog(
            [home],
            [home, N("estoque")],
            [clientes, pedidos, itens, resumo, odd, synonym, other],
            [
                new(home, N("fecha_mes"), SqlRoutineKind.Procedure),
                new(home, N("calcula"), SqlRoutineKind.Function),
                new(home, N("pk_vendas"), SqlRoutineKind.Package),
                new(home, N("abre"), SqlRoutineKind.Procedure, N("pk_vendas")),
            ],
            [home]);
    }

    private static SqlCompletionResult At(DatabaseKind kind, string marked, SqlCatalog? catalog = null, bool automatic = false)
    {
        var offset = marked.IndexOf('|', StringComparison.Ordinal);
        return SqlCompletion.Complete(marked.Remove(offset, 1), offset, kind, catalog ?? Shop(kind), automatic);
    }

    private static string[] Labels(SqlCompletionResult result, params SqlSuggestionKind[] kinds) =>
        result.Items.Where(item => kinds.Length == 0 || kinds.Contains(item.Kind)).Select(item => item.Label.ToLowerInvariant()).ToArray();

    private static string[] Columns(SqlCompletionResult result) => Labels(result, SqlSuggestionKind.Column, SqlSuggestionKind.KeyColumn);

    private static string[] Relations(SqlCompletionResult result) =>
        Labels(result, SqlSuggestionKind.Table, SqlSuggestionKind.View, SqlSuggestionKind.Synonym, SqlSuggestionKind.Cte);

    /// <summary>The text after accepting the suggestion.</summary>
    private static string Accept(DatabaseKind kind, string marked, string label)
    {
        var result = At(kind, marked);
        var item = result.Items.First(item => string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase));
        var sql = marked.Replace("|", "", StringComparison.Ordinal);
        return sql[..result.Start] + item.Insert + sql[result.End..];
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Tables_and_views_come_first_where_a_table_must_be(DatabaseKind kind)
    {
        foreach (var sql in new[]
        {
            "SELECT * FROM |", "SELECT * FROM clientes c JOIN |", "SELECT * FROM clientes c LEFT JOIN |", "INSERT INTO |", "UPDATE |",
            "DELETE FROM |", "SELECT * FROM clientes, |", "SELECT * FROM (SELECT * FROM |) x", kind == MySql ? "REPLACE INTO |" : "MERGE INTO |", "SELECT | FROM x; SELECT * FROM |".Replace("SELECT | ", "SELECT 1 ", StringComparison.Ordinal),
            "SELECT 1 WHERE EXISTS (SELECT 1 FROM |", "ALTER TABLE |", "DROP TABLE |",
        })
        {
            var result = At(kind, sql, automatic: true);
            Assert.True(Relations(result).Contains("clientes"), sql);
            Assert.True(Relations(result).Contains("v_resumo"), sql);
            Assert.True(result.Items[0].Kind is SqlSuggestionKind.Table or SqlSuggestionKind.Synonym, sql);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void A_table_outside_the_path_is_written_with_its_schema(DatabaseKind kind)
    {
        Assert.Equal("select * from estoque.produtos", Accept(kind, "select * from prod|", "produtos"), ignoreCase: true);
        Assert.Equal("select * from estoque.produtos", Accept(kind, "select * from estoque.|", "produtos"), ignoreCase: true);
        Assert.Equal(["produtos"], Relations(At(kind, "select * from estoque.|")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Columns_of_an_alias_of_the_scope(DatabaseKind kind)
    {
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT c.| FROM clientes c")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT * FROM clientes c WHERE c.|")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT * FROM clientes AS c JOIN pedidos p ON p.id = c.|")));
        Assert.Equal(["nome"], Labels(At(kind, "SELECT c.no| FROM clientes c")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT clientes.| FROM clientes")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT x.| FROM cli x")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT clientes.|")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "UPDATE clientes SET nome = 'a' WHERE clientes.|")));
        Assert.Empty(At(kind, "SELECT z.| FROM clientes c").Items);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Inner_queries_see_the_outer_ones_and_the_inner_alias_wins(DatabaseKind kind)
    {
        Assert.Equal(
            ["id", "nome", "cpf"], Labels(At(kind, "SELECT * FROM clientes c WHERE EXISTS (SELECT 1 FROM pedidos p WHERE p.cliente_id = c.|)")));
        Assert.Equal(
            ["id", "cliente_id", "total"], Labels(At(kind, "SELECT * FROM clientes c WHERE EXISTS (SELECT 1 FROM pedidos c WHERE c.|)")));

        // A query of the FROM clause does not see its neighbours.
        Assert.Empty(At(kind, "SELECT * FROM clientes c JOIN (SELECT c.| FROM pedidos p) x ON 1 = 1").Items);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Columns_of_the_tables_in_scope(DatabaseKind kind)
    {
        var one = At(kind, "SELECT | FROM clientes");
        Assert.Equal(["id", "nome", "cpf"], Columns(one));
        Assert.Equal("id", one.Items[0].Insert, ignoreCase: true);

        var two = At(kind, "SELECT | FROM clientes c JOIN pedidos ON 1 = 1");
        Assert.Contains(two.Items, item => string.Equals(item.Insert, "c.nome", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(two.Items, item => string.Equals(item.Insert, "pedidos.total", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("c", Labels(two, SqlSuggestionKind.Alias));
        foreach (var sql in new[]
        {
            "SELECT * FROM clientes WHERE |", "SELECT * FROM clientes WHERE id = 1 AND |", "SELECT * FROM clientes ORDER BY |",
            "SELECT nome, | FROM clientes", "SELECT upper(| FROM clientes", "SELECT * FROM clientes WHERE id = |",
            "SELECT * FROM clientes GROUP BY |", "SELECT CASE WHEN | FROM clientes",
        })
        {
            Assert.True(Columns(At(kind, sql)).Contains("nome"), sql);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Columns_of_the_table_being_written(DatabaseKind kind)
    {
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "INSERT INTO clientes (|")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "INSERT INTO clientes (|) VALUES (1)")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "UPDATE clientes SET |")));
        Assert.Equal(["cpf"], Labels(At(kind, "UPDATE clientes SET nome = 'x', c|")));
        Assert.Equal(["id", "cliente_id", "total"], Columns(At(kind, "INSERT INTO clientes (id) SELECT | FROM pedidos")));
        Assert.DoesNotContain("where", Labels(At(kind, "UPDATE clientes SET |")));
    }

    [Fact]
    public void T_sql_updates_through_the_alias_of_the_from()
    {
        Assert.Equal(["id", "nome", "cpf"], Labels(At(SqlServer, "UPDATE c SET | FROM clientes c")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(SqlServer, "UPDATE clientes SET nome = 'a' OUTPUT inserted.|")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(Postgres, "INSERT INTO clientes (id) VALUES (1) ON CONFLICT (id) DO UPDATE SET nome = excluded.|")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Ctes_are_tables_with_the_columns_they_select(DatabaseKind kind)
    {
        const string with = "WITH ativos AS (SELECT c.id, c.nome AS apelido, count(*) FROM clientes c), soma (chave, valor) AS (SELECT cliente_id, sum(total) FROM pedidos GROUP BY cliente_id) ";
        Assert.Equal(["ativos", "soma"], Relations(At(kind, with + "SELECT * FROM |"))[..2]);
        Assert.Equal(["id", "apelido"], Labels(At(kind, with + "SELECT a.| FROM ativos a")));
        Assert.Equal(["chave", "valor"], Labels(At(kind, with + "SELECT soma.| FROM soma")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "WITH t AS (SELECT * FROM clientes) SELECT t.| FROM t")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "WITH t AS (SELECT c.| FROM clientes c) SELECT * FROM t")));

        // The second one sees the first; the first does not see the second.
        Assert.Contains("a1", Relations(At(kind, "WITH a1 AS (SELECT 1 x FROM clientes), a2 AS (SELECT * FROM |) SELECT 1")));
        Assert.DoesNotContain("a2", Relations(At(kind, "WITH a1 AS (SELECT * FROM |), a2 AS (SELECT 1 x FROM clientes) SELECT 1")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Subqueries_offer_columns_only_when_they_are_certain(DatabaseKind kind)
    {
        Assert.Equal(["id", "total_geral"], Labels(At(kind, "SELECT s.| FROM (SELECT p.id, p.total * 2 total_geral FROM pedidos p) s")));
        Assert.Equal(["id", "nome", "cpf"], Labels(At(kind, "SELECT s.| FROM (SELECT c.* FROM clientes c JOIN pedidos p ON 1 = 1) s")));
        Assert.Equal(["id"], Labels(At(kind, "SELECT s.| FROM (SELECT id FROM clientes UNION ALL SELECT total FROM pedidos) s")));
        Assert.Empty(At(kind, "SELECT s.| FROM (SELECT * FROM nao_carregada) s").Items);
        Assert.Empty(At(kind, "SELECT s.| FROM (SELECT a.*, 1 x FROM funcao(1) a) s").Items);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void On_offers_the_foreign_keys_first(DatabaseKind kind)
    {
        Assert.Equal("p.cliente_id = c.id", At(kind, "SELECT * FROM clientes c JOIN pedidos p ON |", automatic: true).Items[0].Insert, ignoreCase: true);
        Assert.Equal("p.cliente_id = c.id", At(kind, "SELECT * FROM pedidos p JOIN clientes c ON |").Items[0].Insert, ignoreCase: true);
        Assert.Equal("pedidos.cliente_id = clientes.id", At(kind, "SELECT * FROM clientes JOIN pedidos ON |").Items[0].Insert, ignoreCase: true);
        Assert.Equal(
            "i.pedido_id = p.id",
            At(kind, "SELECT * FROM clientes c JOIN pedidos p ON p.cliente_id = c.id JOIN itens_pedido i ON |").Items[0].Insert,
            ignoreCase: true);
        Assert.Equal(
            "SELECT * FROM clientes c JOIN pedidos p ON p.cliente_id = c.id WHERE 1 = 1",
            Accept(kind, "SELECT * FROM clientes c JOIN pedidos p ON cli| WHERE 1 = 1", At(kind, "SELECT * FROM clientes c JOIN pedidos p ON |").Items[0].Label),
            ignoreCase: true);
        Assert.DoesNotContain(At(kind, "SELECT * FROM clientes c JOIN v_resumo r ON |").Items, item => item.Kind == SqlSuggestionKind.Join);
    }

    [Fact]
    public void A_key_of_several_columns_is_one_condition_and_joins_put_related_tables_first()
    {
        var a = new SqlRelation("public", "a", SqlRelationKind.Table) { Shape = new([new("x", "int"), new("y", "int")], []) };
        var z = new SqlRelation("public", "z", SqlRelationKind.Table)
        {
            Shape = new([new("ax", "int"), new("ay", "int")], [new(["ax", "ay"], "public", "a", ["x", "y"])]),
        };
        var b = new SqlRelation("public", "aa", SqlRelationKind.Table);
        var catalog = new SqlCatalog(["public"], ["public"], [a, b, z], [], ["public"]);
        Assert.Equal("z.ax = a.x and z.ay = a.y", At(Postgres, "select * from a join z on |", catalog).Items[0].Insert);
        Assert.Equal("a", At(Postgres, "select * from z join |", catalog).Items[0].Label);
    }

    [Fact]
    public void Names_are_quoted_only_when_the_dialect_needs_it()
    {
        Assert.Equal("SELECT * FROM [Tabela Estranha]", Accept(SqlServer, "SELECT * FROM Tab|", "Tabela Estranha"));
        Assert.Equal("SELECT * FROM \"Tabela Estranha\"", Accept(Postgres, "SELECT * FROM Tab|", "Tabela Estranha"));
        Assert.Equal("SELECT * FROM \"Tabela Estranha\"", Accept(Oracle, "SELECT * FROM Tab|", "Tabela Estranha"));
        Assert.Equal("SELECT t.[order] FROM [Tabela Estranha] t", Accept(SqlServer, "SELECT t.or| FROM [Tabela Estranha] t", "order"));
        Assert.Equal("SELECT t.\"order\" FROM \"Tabela Estranha\" t", Accept(Postgres, "SELECT t.| FROM \"Tabela Estranha\" t", "order"));

        // A quote already typed is kept, with or without the closing one the editor adds.
        Assert.Equal("SELECT * FROM [clientes]", Accept(SqlServer, "SELECT * FROM [cli|]", "clientes"));
        Assert.Equal("SELECT * FROM [clientes]", Accept(SqlServer, "SELECT * FROM [|]", "clientes"));
        Assert.Equal("SELECT * FROM [clientes] WHERE 1 = 1", Accept(SqlServer, "SELECT * FROM [cli| WHERE 1 = 1", "clientes"));
        Assert.Equal("SELECT * FROM \"clientes\"", Accept(Postgres, "SELECT * FROM \"cl|", "clientes"));
        Assert.Equal("SELECT c.\"NOME\" FROM CLIENTES c", Accept(Oracle, "SELECT c.\"N|\" FROM CLIENTES c", "NOME"));
        Assert.Empty(At(SqlServer, "SELECT * FROM [clientes]|").Items);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Nothing_in_strings_comments_numbers_and_parameters(DatabaseKind kind)
    {
        foreach (var sql in new[]
        {
            "SELECT * FROM clientes WHERE nome = 'FROM |'", "SELECT * FROM clientes WHERE nome = 'FROM |", "SELECT 1 -- FROM |",
            "SELECT 1 -- FROM |\nFROM clientes", "/* SELECT * FROM | */ SELECT 1", "/* SELECT * FROM |", "SELECT 1|", "SELECT 1.|",
            "SELECT N'c| FROM clientes", "SELECT 1 -- FROM |\nFROM clientes WHERE nome = 'abc", "/* FROM | */ SELECT 'abc", "/* FROM | */ SELECT 1 /* abc",
        })
        {
            Assert.True(At(kind, sql).Items.Count == 0, sql);
        }

        Assert.NotEmpty(At(kind, "/* a */ SELECT * FROM |").Items);
        Assert.NotEmpty(At(kind, "-- a\nSELECT * FROM |").Items);
        Assert.NotEmpty(At(kind, "SELECT 'it''s' FROM |").Items);
    }

    [Fact]
    public void Nothing_in_the_literals_of_each_dialect()
    {
        Assert.Empty(At(Postgres, "SELECT $$ FROM | $$").Items);
        Assert.Empty(At(Postgres, "SELECT $a$ FROM |").Items);
        Assert.Empty(At(Postgres, "/* /* x */ FROM | */ SELECT 1").Items);
        Assert.Empty(At(Postgres, "SELECT E'\\' FROM |'").Items);
        Assert.Empty(At(Postgres, "SELECT * FROM clientes WHERE id = $1|").Items);
        Assert.Empty(At(Oracle, "SELECT q'[ FROM | ]' FROM dual").Items);
        Assert.Empty(At(Oracle, "SELECT * FROM clientes WHERE id = :i|").Items);
        Assert.Empty(At(SqlServer, "SELECT * FROM clientes WHERE id = @i|").Items);
        Assert.Empty(At(SqlServer, "SELECT * FROM #t|").Items);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Unfinished_text_still_has_a_context(DatabaseKind kind)
    {
        Assert.Contains("nome", Columns(At(kind, "SELECT (|\nFROM clientes")));
        Assert.Contains("nome", Columns(At(kind, "SELECT * FROM clientes WHERE id IN (1, 2 AND |")));
        Assert.Contains("clientes", Relations(At(kind, "SELECT * FROM |\nWHERE 1 = 1")));
        Assert.Contains("clientes", Relations(At(kind, "SELECT ) FROM |")));

        // The statement below is another one, with or without the ';'.
        Assert.Equal(["id", "nome", "cpf"], Columns(At(kind, "SELECT | FROM clientes\nSELECT * FROM pedidos")));
        Assert.Equal(["id", "cliente_id", "total"], Columns(At(kind, "SELECT * FROM clientes\nSELECT | FROM pedidos")));
        Assert.Equal(["id", "cliente_id", "total"], Columns(At(kind, "SELECT ( FROM clientes;\nSELECT | FROM pedidos")));
    }

    [Fact]
    public void Go_and_slash_separate_too()
    {
        Assert.Equal(["mes", "valor"], Columns(At(SqlServer, "SELECT * FROM clientes\nGO\nSELECT * FROM v_resumo WHERE |")));
        Assert.Equal(["mes", "valor"], Columns(At(Oracle, "SELECT * FROM clientes\n/\nSELECT * FROM v_resumo WHERE |")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Snippets_and_statement_words_start_a_statement(DatabaseKind kind)
    {
        var start = At(kind, "|");
        Assert.Equal(["sel", "upd"], Labels(start, SqlSuggestionKind.Snippet));
        Assert.Equal("select", Labels(start)[2]);
        Assert.Equal("sel", Labels(At(kind, "se|"))[0]);
        Assert.Equal("upd", Labels(At(kind, "SELECT 1;\nup|"))[0]);
        Assert.Empty(Labels(At(kind, "SELECT se| FROM clientes"), SqlSuggestionKind.Snippet));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Keywords_and_functions_of_the_dialect(DatabaseKind kind)
    {
        Assert.Equal("from", At(kind, "select * fr|").Items[0].Insert);
        Assert.Equal("FROM", At(kind, "SELECT * FR|").Items[0].Insert);
        Assert.Equal("BY", At(kind, "SELECT * FROM clientes ORDER |").Items[0].Insert);
        Assert.Contains("coalesce", Labels(At(kind, "SELECT coa| FROM clientes"), SqlSuggestionKind.Function));
        Assert.Equal(kind == Oracle, Labels(At(kind, "SELECT nvl| FROM clientes")).Contains("nvl"));
        Assert.Equal(kind == SqlServer, Labels(At(kind, "SELECT getd| FROM clientes")).Contains("getdate"));
        Assert.Equal(kind == Postgres, Labels(At(kind, "SELECT date_t| FROM clientes")).Contains("date_trunc"));

        // An alias of one letter is not turned into a keyword by Enter.
        Assert.Empty(At(kind, "SELECT * FROM clientes c|").Items);
        Assert.Contains("where", Labels(At(kind, "SELECT * FROM clientes wh|")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void A_blank_opens_the_list_only_where_a_name_must_come(DatabaseKind kind)
    {
        Assert.Empty(At(kind, "SELECT nome |", automatic: true).Items);
        Assert.Empty(At(kind, "SELECT * FROM clientes |", automatic: true).Items);
        Assert.Empty(At(kind, " |", automatic: true).Items);
        Assert.NotEmpty(At(kind, "SELECT * FROM |", automatic: true).Items);
        Assert.NotEmpty(At(kind, "UPDATE clientes SET |", automatic: true).Items);
    }

    [Fact]
    public void Procedures_after_exec_and_members_of_a_package()
    {
        Assert.Contains("fecha_mes", Labels(At(SqlServer, "EXEC |"), SqlSuggestionKind.Procedure));
        Assert.Contains("fecha_mes", Labels(At(Postgres, "CALL |"), SqlSuggestionKind.Procedure));
        Assert.Contains("fecha_mes", Labels(At(SqlServer, "EXEC dbo.|")));
        Assert.Equal(["abre"], Labels(At(Oracle, "CALL pk_vendas.|")));
        Assert.Equal(["abre"], Labels(At(Oracle, "BEGIN\n  pk_vendas.|\nEND;")));
        Assert.Equal("dbo.calcula", At(SqlServer, "SELECT calc| FROM clientes").Items[0].Insert);
    }

    [Fact]
    public void From_inside_a_function_is_not_a_table()
    {
        Assert.DoesNotContain("clientes", Relations(At(Postgres, "SELECT extract(year FROM |) FROM pedidos")));
        Assert.Contains("total", Columns(At(Postgres, "SELECT extract(year FROM |) FROM pedidos")));
        Assert.DoesNotContain("clientes", Relations(At(Postgres, "SELECT * FROM pedidos WHERE id IS DISTINCT FROM |")));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void What_is_not_loaded_is_reported(DatabaseKind kind)
    {
        var catalog = Shop(kind, loaded: false);
        var result = At(kind, "SELECT c.| FROM clientes c", catalog);
        Assert.Empty(result.Items);
        Assert.True(result.IsIncomplete);
        Assert.Equal("clientes", Assert.Single(result.Missing).Name, ignoreCase: true);
        Assert.Equal(
            ["clientes", "pedidos"],
            SqlCompletion.FindUnloaded("SELECT * FROM cli c JOIN pedidos p ON c.id = p.id", kind, catalog, 10).Select(r => r.Name.ToLowerInvariant()));
    }

    [Fact]
    public void An_engine_without_a_vocabulary_gets_nothing()
    {
        const DatabaseKind kind = (DatabaseKind)99;
        Assert.Empty(SqlCompletion.Complete("SELECT * FROM ", 14, kind, Shop(Postgres)).Items);
        Assert.Empty(SqlDiagnostics.Check("SELECT ( FROM x", kind, Shop(Postgres)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void No_position_of_any_text_throws(DatabaseKind kind)
    {
        string[] texts =
        [
            "WITH a (x) AS (SELECT TOP (5) c.*, [d e], \"f\" FROM dbo.clientes c), b AS (SELECT 1) INSERT INTO t (a, b) SELECT * FROM a, (b JOIN c ON b.x = c.y) PIVOT (sum(x) FOR y IN (1)) p WHERE x = 'a''b' -- c\nGO\nUPDATE t SET a = $1, b = @c;",
            "MERGE INTO clientes c USING (SELECT * FROM pedidos@link) p ON (c.id = p.id) WHEN MATCHED THEN UPDATE SET c.nome = p.nome WHEN NOT MATCHED THEN INSERT (id) VALUES (p.id);\n/\nBEGIN FOR r IN (SELECT 1 FROM dual) LOOP NULL; END LOOP; END;",
            "INSERT IGNORE INTO `a``b`.`` (`x`, y) VALUES ('it\\'s', \"a\\\"\", ?), (N'x', 1.5e) # c `\n AS new ON DUPLICATE KEY UPDATE y = new.y, x = @a := 1; SELECT /*+ x */ /*! y */ (1; DELETE a, `b`.* FROM t a STRAIGHT_JOIN b USE INDEX FOR JOIN (i) WHERE a.from = @@global.x -- d\n--\u00e9 {} \\ $x 1e5x `c`.1d `\u0130` /*! z",
            ")))((('\"[$$/*", "SELECT ... FROM ..a..b. JOIN , ON . = ) SELECT WITH AS (", "SELECT a.b.c.d.* FROM (((", "",
        ];
        foreach (var text in texts)
        {
            for (var length = 0; length <= text.Length; length++)
            {
                _ = SqlCompletion.Complete(text, length, kind, Shop(kind));
                _ = SqlCompletion.Complete(text[..length], length, kind, Shop(kind));
                _ = SqlDiagnostics.Check(text[..length], kind, Shop(kind));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Answers_fast_with_five_thousand_tables(DatabaseKind kind)
    {
        var relations = Enumerable.Range(0, 5_000).Select(i => new SqlRelation(i % 2 == 0 ? "A" : "B", $"TABELA_{i:0000}_CADASTRO", SqlRelationKind.Table)
        {
            Shape = new(
                Enumerable.Range(0, 40).Select(c => new SqlColumn($"COLUNA_{c}", "int")).ToArray(),
                [new(["COLUNA_1"], "A", $"TABELA_{i / 2 * 2:0000}_CADASTRO", ["COLUNA_0"])]),
        }).ToArray();
        var catalog = new SqlCatalog(["A"], ["A", "B"], relations, [], ["A", "B"]);
        var script = string.Concat(Enumerable.Repeat("SELECT a.COLUNA_1, b.COLUNA_2 FROM TABELA_0001_CADASTRO a JOIN TABELA_0002_CADASTRO b ON a.COLUNA_1 = b.COLUNA_0 WHERE a.COLUNA_3 = 'x';\n", 200));
        string[] ends =
        [
            "SELECT * FROM |", "SELECT * FROM TAB|", "SELECT * FROM CAD|", "SELECT | FROM TABELA_0000_CADASTRO a JOIN TABELA_0002_CADASTRO b ON 1 = 1",
            "SELECT * FROM TABELA_0000_CADASTRO a JOIN TABELA_0002_CADASTRO b ON |", "SELECT * FROM TABELA_0000_CADASTRO a WHERE a.|", "|",
        ];
        foreach (var end in ends)
        {
            _ = At(kind, script + end, catalog);
        }

        var worst = 0d;
        foreach (var end in ends)
        {
            var times = new List<double>();
            for (var i = 0; i < 11; i++)
            {
                var watch = Stopwatch.StartNew();
                Assert.NotEmpty(At(kind, script + end, catalog).Items);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            Console.WriteLine($"{kind} {end}: median {times[5]:0.0} ms, slowest {times[^1]:0.0} ms");
            worst = Math.Max(worst, times[0]); // the fastest: the others also measure what else the machine is doing
        }

        Assert.True(worst < 50, $"{worst:0.0} ms");
    }
}
