using Doorman.Core;
using Xunit;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>The Console's single-table reader (phase 4.2): what the grid may edit, and every shape it refuses.</summary>
public sealed class SelectSourceReaderTests
{
    [Theory]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM CLIENTES", "CLIENTES")]
    [InlineData(DatabaseKind.Oracle, "select c.* from vendas.clientes c where c.id > 10 order by c.nome;", "vendas.clientes")]
    [InlineData(DatabaseKind.SqlServer, "SELECT TOP (100) [ID], NOME FROM [dbo].[Clientes] WITH (NOLOCK) WHERE ATIVO = 1", "[dbo].[Clientes]")]
    [InlineData(DatabaseKind.SqlServer, "SELECT ID FROM CLIENTES c OPTION (RECOMPILE)", "CLIENTES")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT id, nome FROM \"Vendas\".\"Clientes\" AS c WHERE id IN (SELECT cliente_id FROM pedidos) LIMIT 10", "\"Vendas\".\"Clientes\"")]
    [InlineData(DatabaseKind.Oracle, "SELECT ID FROM CLIENTES FETCH FIRST 10 ROWS ONLY", "CLIENTES")]
    [InlineData(DatabaseKind.Oracle, "SELECT ID FROM A START WITH ID IN (1, 2) CONNECT BY PRIOR ID = PAI ORDER SIBLINGS BY ID, PAI", "A")]
    [InlineData(DatabaseKind.SqlServer, "SELECT ID FROM A WHERE X IS DISTINCT FROM Y AND Z IS NOT DISTINCT FROM 1 ORDER BY ID, X", "A")]
    [InlineData(DatabaseKind.SqlServer, "SELECT ID FROM A WHERE ID IN (SELECT ID FROM B start, C)", "A")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT id FROM a WHERE x IS DISTINCT FROM y ORDER BY id, x LIMIT 10 OFFSET 5", "a")]
    [InlineData(DatabaseKind.MySql, "SELECT id FROM a ORDER BY id, x LIMIT 10, 5", "a")]
    public void Reads_one_table(DatabaseKind dialect, string sql, string table)
    {
        var source = SelectSourceReader.Read(sql, dialect);

        Assert.True(source.IsSingleTable, source.Refusal.ToString());
        Assert.Equal(table, source.Table);
    }

    [Fact]
    public void Reads_the_select_list()
    {
        var source = SelectSourceReader.Read("SELECT c.ID, NOME AS N, \"Tipo\" t, UPPER(NOME) AS U, 1, c.* FROM CLIENTES c", DatabaseKind.Oracle);

        Assert.True(source.IsSingleTable);
        Assert.Collection(
            source.Items,
            item => Assert.Equal(new SelectItem(SelectItemKind.Column, "ID", false, null), item),
            item => Assert.Equal(new SelectItem(SelectItemKind.Column, "NOME", false, "N"), item),
            item => Assert.Equal(new SelectItem(SelectItemKind.Column, "Tipo", true, "t"), item),
            item => Assert.Equal(new SelectItem(SelectItemKind.Expression, Alias: "U"), item),
            item => Assert.Equal(SelectItemKind.Expression, item.Kind),
            item => Assert.Equal(SelectItemKind.Star, item.Kind));
    }

    [Fact]
    public void A_sql_server_assignment_alias_is_an_expression()
    {
        var source = SelectSourceReader.Read("SELECT X = ID FROM CLIENTES", DatabaseKind.SqlServer);

        Assert.Equal(new SelectItem(SelectItemKind.Expression, Alias: "X"), Assert.Single(source.Items));
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A JOIN B ON A.ID = B.ID", SelectSourceRefusal.Join)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A a LEFT OUTER JOIN B b ON a.ID = b.ID", SelectSourceRefusal.Join)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM A CROSS APPLY F(A.ID)", SelectSourceRefusal.Join)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A, B WHERE A.ID = B.ID", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM B start, SECRET", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM B limit, SECRET", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM B start JOIN SECRET ON 1 = 1", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM B offset, SECRET", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.PostgreSql, "SELECT * FROM b start, secret", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.MySql, "SELECT * FROM b start, secret", SelectSourceRefusal.MultipleTables)]
    [InlineData(DatabaseKind.Oracle, "SELECT TIPO, COUNT(*) FROM A GROUP BY TIPO", SelectSourceRefusal.GroupBy)]
    [InlineData(DatabaseKind.PostgreSql, "SELECT id FROM a HAVING count(*) > 1", SelectSourceRefusal.GroupBy)]
    [InlineData(DatabaseKind.Oracle, "SELECT DISTINCT TIPO FROM A", SelectSourceRefusal.Distinct)]
    [InlineData(DatabaseKind.Oracle, "SELECT UNIQUE TIPO FROM A", SelectSourceRefusal.Distinct)]
    [InlineData(DatabaseKind.SqlServer, "SELECT TOP 5 DISTINCT TIPO FROM A", SelectSourceRefusal.Distinct)]
    [InlineData(DatabaseKind.Oracle, "SELECT ID FROM A UNION SELECT ID FROM B", SelectSourceRefusal.SetOperation)]
    [InlineData(DatabaseKind.Oracle, "SELECT ID FROM A MINUS SELECT ID FROM B", SelectSourceRefusal.SetOperation)]
    [InlineData(DatabaseKind.SqlServer, "SELECT COUNT(*) FROM A", SelectSourceRefusal.Aggregate)]
    [InlineData(DatabaseKind.PostgreSql, "SELECT max(id) FROM a WHERE id > 1", SelectSourceRefusal.Aggregate)]
    [InlineData(DatabaseKind.SqlServer, "SELECT ID, ROW_NUMBER() OVER (ORDER BY ID) FROM A", SelectSourceRefusal.WindowFunction)]
    [InlineData(DatabaseKind.SqlServer, "SELECT ID, SUM(V) OVER (PARTITION BY T) AS S FROM A", SelectSourceRefusal.Aggregate)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM (SELECT * FROM A)", SelectSourceRefusal.Subquery)]
    [InlineData(DatabaseKind.PostgreSql, "SELECT * FROM generate_series(1, 3)", SelectSourceRefusal.TableFunction)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A@REMOTO", SelectSourceRefusal.RemoteObject)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM OUTRA.dbo.A", SelectSourceRefusal.RemoteObject)]
    [InlineData(DatabaseKind.Oracle, "WITH X AS (SELECT * FROM A) SELECT * FROM X", SelectSourceRefusal.CommonTableExpression)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A; SELECT * FROM B", SelectSourceRefusal.NotSingleRead)]
    [InlineData(DatabaseKind.Oracle, "UPDATE A SET X = 1", SelectSourceRefusal.NotSingleRead)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A FOR UPDATE", SelectSourceRefusal.NotSingleRead)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * INTO B FROM A", SelectSourceRefusal.NotSingleRead)]
    [InlineData(DatabaseKind.Oracle, "SELECT SYSDATE", SelectSourceRefusal.NoTable)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A PIVOT (SUM(V) FOR T IN (1, 2))", SelectSourceRefusal.Unsupported)]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM A AS OF TIMESTAMP SYSDATE - 1", SelectSourceRefusal.Unsupported)]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM A FOR XML AUTO", SelectSourceRefusal.Unsupported)]
    public void Refuses_what_is_not_one_table(DatabaseKind dialect, string sql, SelectSourceRefusal expected)
    {
        var source = SelectSourceReader.Read(sql, dialect);

        Assert.False(source.IsSingleTable);
        Assert.Equal(expected, source.Refusal);
        Assert.Null(source.Table);
    }

    [Fact]
    public void Subqueries_in_where_and_select_are_fine()
    {
        var source = SelectSourceReader.Read(
            "SELECT ID, (SELECT COUNT(*) FROM PEDIDOS P WHERE P.CLIENTE = C.ID) AS N FROM CLIENTES C WHERE EXISTS (SELECT 1 FROM X JOIN Y ON 1 = 1)",
            DatabaseKind.Oracle);

        // A scalar subquery is an expression column: the rows still come from one table.
        Assert.True(source.IsSingleTable, source.Refusal.ToString());
        Assert.Equal(new SelectItem(SelectItemKind.Expression, Alias: "N"), source.Items[1]);

        source = SelectSourceReader.Read(
            "SELECT ID, NOME FROM CLIENTES C WHERE EXISTS (SELECT 1 FROM X JOIN Y ON 1 = 1 GROUP BY X.A UNION SELECT 2 FROM Z)",
            DatabaseKind.Oracle);
        Assert.True(source.IsSingleTable, source.Refusal.ToString());
    }

    [Fact]
    public void Never_throws_on_bad_input()
    {
        Assert.Equal(SelectSourceRefusal.NotSingleRead, SelectSourceReader.Read("SELECT 'x FROM A", DatabaseKind.Oracle).Refusal);
        Assert.Equal(SelectSourceRefusal.NotSingleRead, SelectSourceReader.Read("", DatabaseKind.SqlServer).Refusal);
        Assert.Equal(SelectSourceRefusal.NotSingleRead, SelectSourceReader.Read("SELECT * FROM A", (DatabaseKind)99).Refusal);
    }
}
