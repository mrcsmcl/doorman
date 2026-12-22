using Doorman.Core;
using Doorman.SqlAnalysis.Completion;

namespace Doorman.SqlAnalysis.Tests.Completion;

/// <summary>What only MySQL and MariaDB have.</summary>
public sealed partial class SqlCompletionTests
{
    private static readonly string[] Clientes = ["id", "nome", "cpf"];

    private static string[] Inserts(SqlCompletionResult result, params SqlSuggestionKind[] kinds) =>
        result.Items.Where(item => kinds.Contains(item.Kind)).Select(item => item.Insert).ToArray();

    [Fact]
    public void MySql_quotes_with_backticks_only_when_needed()
    {
        Assert.Equal("SELECT * FROM clientes", Accept(MySql, "SELECT * FROM cli|", "clientes"));
        Assert.Equal("SELECT * FROM `Tabela Estranha`", Accept(MySql, "SELECT * FROM Tab|", "Tabela Estranha"));
        Assert.Equal("SELECT t.`order` FROM `Tabela Estranha` t", Accept(MySql, "SELECT t.or| FROM `Tabela Estranha` t", "order"));
        Assert.Equal("SELECT `Tabela Estranha`.`Coluna Um` FROM `Tabela Estranha`", Accept(MySql, "SELECT `Tabela Estranha`.Col| FROM `Tabela Estranha`", "Coluna Um"));

        // A backtick already typed is kept, with or without the closing one the editor adds.
        Assert.Equal("SELECT * FROM `clientes`", Accept(MySql, "SELECT * FROM `cli|`", "clientes"));
        Assert.Equal("SELECT * FROM `clientes`", Accept(MySql, "SELECT * FROM `|`", "clientes"));
        Assert.Equal("SELECT * FROM `clientes`", Accept(MySql, "SELECT * FROM `|", "clientes"));
        Assert.Equal("SELECT * FROM `clientes` WHERE 1 = 1", Accept(MySql, "SELECT * FROM `cli| WHERE 1 = 1", "clientes"));
        Assert.Equal("SELECT * FROM `clientes` c WHERE `c`.id = 1", Accept(MySql, "SELECT * FROM `|` c WHERE `c`.id = 1", "clientes"));
        Assert.Equal("SELECT c.`nome` FROM clientes c", Accept(MySql, "SELECT c.`|` FROM clientes c", "nome"));
        Assert.Empty(At(MySql, "SELECT * FROM `clientes`|").Items);

        string[] names = ["simples", "Com_Maiuscula$1", "2024", "2024_vendas", "a-b", "a`b", "rank", "a.b", "$x", "pre\u00e7o"];
        var catalog = new SqlCatalog(["loja"], ["loja"], names.Select(name => new SqlRelation("loja", name, SqlRelationKind.Table)), [], ["loja"]);
        Assert.Equal(
            ["Com_Maiuscula$1", "`$x`", "`2024_vendas`", "`2024`", "`a-b`", "`a.b`", "`a``b`", "`rank`", "pre\u00e7o", "simples"],
            Inserts(At(MySql, "SELECT * FROM |", catalog), SqlSuggestionKind.Table).Order(StringComparer.Ordinal)
                .OrderBy(name => name[0] == '`' ? 1 : char.IsUpper(name[0]) ? 0 : 2));
    }

    [Fact]
    public void MySql_qualifies_with_a_quoted_name_that_has_dots_and_quotes_in_it()
    {
        var odd = new SqlRelation("loja", "a.\"b", SqlRelationKind.Table) { Shape = new([new("x", "int")], []) };
        var catalog = new SqlCatalog(["loja"], ["loja"], [odd, new("loja", "c", SqlRelationKind.Table) { Shape = new([new("y", "int")], []) }], [], ["loja"]);
        var items = At(MySql, "SELECT | FROM loja.`a.\"b` JOIN c ON 1 = 1", catalog).Items;
        Assert.Contains("`a.\"b`.x", items.Select(item => item.Insert));
        Assert.Contains("c.y", items.Select(item => item.Insert));
    }

    [Fact]
    public void MySql_strings_and_comments()
    {
        foreach (var sql in new[]
        {
            "SELECT 1 # FROM |", "SELECT 1 # it's `a FROM |\nFROM clientes", "SELECT 1 -- FROM |", "SELECT 1 --|", "SELECT 1 --\tFROM |",
            "SELECT \"FROM |\"", "SELECT \"FROM |", "SELECT \"a\\\" FROM |\"", "SELECT 'a\\' FROM |'", "SELECT 'a\\' FROM |", "SELECT 'a\"' , \"' FROM |",
            "SELECT /*+ FROM | */ 1", "SELECT /*! FROM | */ 1", "SELECT /*! FROM |", "SELECT x'4| FROM clientes",
            "SELECT * FROM clientes WHERE id = @i|", "SELECT * FROM clientes WHERE id = @|", "SELECT @@session.|", "SELECT @@so|",
            "SELECT * FROM clientes WHERE id = ?|", "SELECT 1.5e|", "SELECT 1 # FROM |\nFROM clientes /*+ x */", "/*+ a */ SELECT 1 # FROM |\n/*! b */",
        })
        {
            Assert.True(At(MySql, sql).Items.Count == 0, sql);
        }

        foreach (var sql in new[]
        {
            "SELECT 1 # it's `a\nFROM |", "SELECT 1 -- it's `a\nFROM |", "SELECT 5--3 FROM |", "SELECT 5--n FROM |", "SELECT 'a\\'' FROM |", "SELECT 'a\\\\' FROM |",
            "SELECT \"a\\\"\" FROM |", "SELECT 'a\"' FROM |", "SELECT \"it's\" FROM |", "SELECT /*+ x */ 1 FROM |", "SELECT 1 FROM /*! x */ |",
            "SELECT ?, {, \\, $, :=, 1.5e, 1e5x FROM |", "SELECT --\u00e9 FROM |", "SELECT 'aberto\nFROM |", "SELECT ``, 1 FROM |", "SELECT (1;\nSELECT 2 FROM |",
        })
        {
            Assert.True(Relations(At(MySql, sql)).Contains("clientes"), sql);
        }
    }

    [Fact]
    public void MySql_variables_and_names_after_a_dot_are_not_keywords()
    {
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT * FROM clientes c WHERE c.id BETWEEN @from AND @to AND |")));
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT * FROM clientes c WHERE c.from = 1 AND c.where = 2 AND |")));
        Assert.Equal(Clientes, Labels(At(MySql, "SELECT c.|\nFROM clientes c")));
        Assert.Equal(Clientes, Labels(At(MySql, "SELECT @from, c.| FROM clientes c")));
    }

    [Fact]
    public void MySql_updates_several_tables()
    {
        Assert.Contains("pedidos", Relations(At(MySql, "UPDATE clientes c, |", automatic: true)));
        Assert.Contains("pedidos", Relations(At(MySql, "UPDATE clientes c JOIN |", automatic: true)));
        Assert.Contains("clientes", Relations(At(MySql, "UPDATE LOW_PRIORITY IGNORE |", automatic: true)));
        Assert.Equal("p.cliente_id = c.id", At(MySql, "UPDATE clientes c JOIN pedidos p ON |").Items[0].Insert);
        string[] both = ["c.id", "c.nome", "c.cpf", "p.id", "p.cliente_id", "p.total"];
        foreach (var sql in new[]
        {
            "UPDATE clientes c JOIN pedidos p ON p.cliente_id = c.id SET |", "UPDATE clientes c, pedidos p SET c.nome = 'x', |",
            "UPDATE IGNORE clientes c, pedidos p SET |",
        })
        {
            Assert.Equal(both, At(MySql, sql, automatic: true).Items.Select(item => item.Insert));
        }

        Assert.Equal(["id", "cliente_id", "total"], Labels(At(MySql, "UPDATE clientes c, pedidos p SET p.|")));
        Assert.Equal(both, Inserts(At(MySql, "UPDATE clientes c, pedidos p SET c.nome = |"), SqlSuggestionKind.Column, SqlSuggestionKind.KeyColumn));
        Assert.Equal(both, Inserts(At(MySql, "UPDATE clientes c, pedidos p SET c.nome = 'x' WHERE |"), SqlSuggestionKind.Column, SqlSuggestionKind.KeyColumn));
        Assert.Equal(Clientes, Labels(At(MySql, "UPDATE LOW_PRIORITY clientes SET |")));
    }

    [Fact]
    public void MySql_deletes_from_several_tables()
    {
        Assert.Equal(["c", "p"], Labels(At(MySql, "DELETE | FROM clientes c JOIN pedidos p ON 1 = 1", automatic: true))[..2]);
        Assert.Equal("p", At(MySql, "DELETE c, p| FROM clientes c JOIN pedidos p ON 1 = 1").Items[0].Insert);
        Assert.Contains("clientes", Relations(At(MySql, "DELETE QUICK IGNORE FROM |", automatic: true)));
        Assert.Contains("from", Labels(At(MySql, "DELETE QUICK |")));
        foreach (var sql in new[]
        {
            "DELETE c, p FROM clientes c JOIN pedidos p ON 1 = 1 WHERE c.|", "DELETE FROM c, p USING clientes c JOIN pedidos p ON 1 = 1 WHERE c.|",
            "DELETE c.*, p.* FROM clientes c, pedidos p WHERE c.|", "DELETE clientes FROM clientes JOIN pedidos ON 1 = 1 WHERE clientes.|",
        })
        {
            Assert.Equal(Clientes, Labels(At(MySql, sql)));
        }

        Assert.Equal("p.cliente_id = c.id", At(MySql, "DELETE c FROM clientes c JOIN pedidos p ON |").Items[0].Insert);
        Assert.Equal(Clientes, Columns(At(MySql, "DELETE FROM clientes WHERE |")));
    }

    [Fact]
    public void MySql_inserts()
    {
        const string insert = "INSERT INTO clientes (id, nome) VALUES (1, 'a') ";
        foreach (var sql in new[]
        {
            "INSERT IGNORE INTO clientes (|", "INSERT clientes (|", "REPLACE INTO clientes (|) VALUES (1)", "REPLACE clientes (|", "INSERT INTO clientes PARTITION (p0) (|",
            "INSERT INTO clientes SET |", "INSERT INTO clientes SET id = 1, |", "REPLACE INTO clientes SET |",
            insert + "ON DUPLICATE KEY UPDATE |", insert + "ON DUPLICATE KEY UPDATE nome = VALUES(nome), |", insert + "ON DUPLICATE KEY UPDATE nome = CONCAT(nome, 'x'), |",
            insert + "AS novo ON DUPLICATE KEY UPDATE nome = novo.|", insert + "ON DUPLICATE KEY UPDATE nome = clientes.|",
            "INSERT INTO clientes (id) SELECT id FROM pedidos ON DUPLICATE KEY UPDATE |",
        })
        {
            Assert.Equal((sql, string.Join(' ', Clientes)), (sql, string.Join(' ', Labels(At(MySql, sql, automatic: true)))));
        }

        Assert.Equal(Clientes, Columns(At(MySql, insert + "ON DUPLICATE KEY UPDATE nome = |")));
        Assert.Equal(Clientes, Columns(At(MySql, insert + "ON DUPLICATE KEY UPDATE nome = VALUES(|)")));
        Assert.Contains(
            "clientes.nome", Inserts(At(MySql, "INSERT INTO clientes (id) SELECT id FROM pedidos ON DUPLICATE KEY UPDATE nome = |"), SqlSuggestionKind.Column));
        Assert.Equal(["id", "cliente_id", "total"], Columns(At(MySql, "REPLACE INTO clientes (id) SELECT | FROM pedidos")));
        Assert.Equal(["id", "cliente_id", "total"], Columns(At(MySql, insert + "ON DUPLICATE KEY UPDATE nome = 'x'\nSELECT | FROM pedidos")));
        Assert.Equal("DUPLICATE", Assert.Single(At(MySql, insert + "ON |").Items).Insert);
        Assert.Equal("KEY", At(MySql, insert + "ON DUPLICATE |").Items[0].Insert);
        Assert.Equal("UPDATE", Assert.Single(At(MySql, insert + "ON DUPLICATE KEY |").Items).Insert);

        // The same words as functions.
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT REPLACE(|, 'a', 'b') FROM clientes")));
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT INSERT(nome, 1, 1, 'x'), | FROM clientes")));
    }

    [Fact]
    public void MySql_calls_procedures_only()
    {
        Assert.Equal(["fecha_mes"], Labels(At(MySql, "CALL |", automatic: true), SqlSuggestionKind.Procedure, SqlSuggestionKind.Function, SqlSuggestionKind.Package));
        Assert.Contains("fecha_mes", Labels(At(MySql, "CALL public.|")));
        Assert.DoesNotContain("calcula", Labels(At(MySql, "CALL public.|")));
        Assert.Contains("calcula", Labels(At(MySql, "SELECT calc| FROM clientes"), SqlSuggestionKind.Function));
    }

    [Fact]
    public void MySql_joins_hints_and_options()
    {
        Assert.Contains("pedidos", Relations(At(MySql, "SELECT * FROM clientes c STRAIGHT_JOIN |", automatic: true)));
        Assert.Equal("p.cliente_id = c.id", At(MySql, "SELECT * FROM clientes c STRAIGHT_JOIN pedidos p ON |").Items[0].Insert);
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT STRAIGHT_JOIN | FROM clientes")));
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT SQL_NO_CACHE | FROM clientes")));
        Assert.Equal(["id", "x"], Labels(At(MySql, "SELECT s.| FROM (SELECT SQL_CALC_FOUND_ROWS DISTINCT id, id DIV total, total x FROM pedidos) s")));
        foreach (var sql in new[]
        {
            "SELECT * FROM clientes USE INDEX (ix) JOIN pedidos p ON 1 = 1 WHERE p.|",
            "SELECT * FROM clientes c FORCE INDEX FOR JOIN (ix), pedidos p WHERE p.|",
            "SELECT * FROM clientes c IGNORE INDEX FOR ORDER BY (ix), pedidos p WHERE p.|",
            "SELECT * FROM clientes PARTITION (p0) c, pedidos PARTITION (p1) p WHERE p.|",
            "SELECT p.| FROM clientes c STRAIGHT_JOIN pedidos p LOCK IN SHARE MODE",
        })
        {
            Assert.True(Labels(At(MySql, sql)).SequenceEqual(["id", "cliente_id", "total"]), sql);
        }

        Assert.Contains("clientes", Relations(At(MySql, "DESCRIBE |", automatic: true)));
        Assert.Contains("clientes", Relations(At(MySql, "SHOW CREATE TABLE |", automatic: true)));
        Assert.Equal(Clientes, Columns(At(MySql, "SELECT * FROM clientes WHERE nome REGEXP |")));
    }

    [Fact]
    public void MySql_limits_with_limit()
    {
        Assert.Equal("SELECT ${2:*}\nFROM $1\nLIMIT ${3:100}$0", At(MySql, "SEL|").Items[0].Insert);
        Assert.Contains("limit", Labels(At(MySql, "SELECT * FROM clientes li|")));
        Assert.DoesNotContain("top", Labels(At(MySql, "SELECT to| FROM clientes"), SqlSuggestionKind.Keyword));
        Assert.DoesNotContain("merge", Labels(At(MySql, "me|")));
    }
}
