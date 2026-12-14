using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>Saved queries carry named parameters (:name, @name); the analyzer must read them like any other SQL.</summary>
public sealed class BindParameterTests
{
    [Fact]
    public void Oracle_select_with_bind_variables_is_a_plain_read()
    {
        var r = SqlTestHelper.Oracle("SELECT ID FROM VENDAS.PEDIDOS WHERE CLIENTE_ID = :CLIENTE_ID AND DATA >= :desde");

        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Equal(["VENDAS.PEDIDOS"], SqlTestHelper.Refs(r));
    }

    [Fact]
    public void SqlServer_select_with_parameters_is_a_plain_read()
    {
        var r = SqlTestHelper.SqlServer("SELECT ID FROM dbo.PEDIDOS WHERE CLIENTE_ID = @cliente_id AND DATA >= @desde");

        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.IsReadOnly);
        Assert.Equal(["dbo.PEDIDOS"], SqlTestHelper.Refs(r));
    }

    [Fact]
    public void Writes_with_parameters_still_need_their_permission()
    {
        var oracle = SqlTestHelper.Oracle("UPDATE PEDIDOS SET STATUS = :s WHERE ID = :id");
        var sqlServer = SqlTestHelper.SqlServer("DELETE FROM PEDIDOS WHERE ID = @id");

        Assert.Equal([SqlPermission.Update], SqlTestHelper.Perms(oracle));
        Assert.Equal([SqlPermission.Delete], SqlTestHelper.Perms(sqlServer));
        Assert.False(oracle.IsReadOnly);
        Assert.False(sqlServer.IsReadOnly);
    }
}
