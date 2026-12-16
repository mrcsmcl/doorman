namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>The "parecida" rule of <see cref="GrantScope"/>: what matches, what never does, and what can be granted.</summary>
public sealed class GrantScopeTests
{
    private static readonly ClientContext Client = GatewayFixture.NewClient();

    private static SqlStatement Update(params string[] objects) =>
        Analyses.Statement(StatementKind.Update, objects: objects);

    private static SqlStatement Delete(params string[] objects) =>
        Analyses.Statement(StatementKind.Delete, objects: objects);

    private static SqlStatement Select(params string[] objects) =>
        Analyses.Statement(StatementKind.Select, objects: objects);

    /// <summary>A request as the gateway builds it: operations and permissions derived from the statements.</summary>
    private static ApprovalRequest Request(ClientContext client, string connection, params SqlStatement[] statements)
    {
        var analysis = Analyses.Of(statements);
        return new ApprovalRequest
        {
            Client = client,
            ConnectionName = connection,
            Sql = string.Join("; ", statements.Select(statement => statement.Text)),
            Operations = statements.Select(statement => statement.Kind).Distinct().ToArray(),
            Permissions = analysis.RequiredPermissions.Order().ToArray(),
            Statements = statements,
        };
    }

    private static ApprovalRequest Request(params SqlStatement[] statements) => Request(Client, "VENDAS_DEV", statements);

    private static bool Matches(ApprovalRequest granted, ApprovalRequest candidate) =>
        GrantScope.For(granted)!.Equals(GrantScope.For(candidate));

    [Fact]
    public void Same_kind_and_objects_with_other_text_match()
    {
        var granted = Request(Analyses.Statement(StatementKind.Update, "UPDATE CLIENTES SET A = 1 WHERE ID = 1", objects: "CLIENTES"));
        var candidate = Request(Analyses.Statement(StatementKind.Update, "UPDATE CLIENTES SET B = 2 WHERE ID = 7", objects: "CLIENTES"));

        Assert.True(Matches(granted, candidate));
    }

    [Fact]
    public void Objects_and_connection_compare_case_insensitively()
    {
        var granted = Request(Client, "VENDAS_DEV", Update("VENDAS.CLIENTES"));

        Assert.True(Matches(granted, Request(Client, "vendas_dev", Update("vendas.Clientes"))));
    }

    [Fact]
    public void A_schema_qualified_name_is_another_object()
    {
        Assert.False(Matches(Request(Update("CLIENTES")), Request(Update("VENDAS.CLIENTES"))));
    }

    [Fact]
    public void Another_object_does_not_match()
    {
        Assert.False(Matches(Request(Update("CLIENTES")), Request(Update("PEDIDOS"))));
    }

    [Fact]
    public void An_extra_object_does_not_match()
    {
        Assert.False(Matches(Request(Select("CLIENTES")), Request(Select("CLIENTES", "PEDIDOS"))));
        Assert.False(Matches(Request(Select("CLIENTES", "PEDIDOS")), Request(Select("CLIENTES"))));
    }

    [Fact]
    public void The_objects_of_a_read_match_in_any_order()
    {
        Assert.True(Matches(Request(Select("CLIENTES", "PEDIDOS")), Request(Select("pedidos", "CLIENTES"))));
    }

    [Fact]
    public void Update_never_covers_delete_nor_another_operation()
    {
        var granted = Request(Update("CLIENTES"));

        Assert.False(Matches(granted, Request(Delete("CLIENTES"))));
        Assert.False(Matches(granted, Request(Analyses.Statement(StatementKind.Insert, objects: "CLIENTES"))));
        Assert.False(Matches(granted, Request(Select("CLIENTES"))));
    }

    [Fact]
    public void Another_client_or_connection_does_not_match()
    {
        var granted = Request(Update("CLIENTES"));

        Assert.False(Matches(granted, Request(GatewayFixture.NewClient("Cursor"), "VENDAS_DEV", Update("CLIENTES"))));
        Assert.False(Matches(granted, Request(Client, "ESTOQUE_HML", Update("CLIENTES"))));
    }

    [Fact]
    public void A_plain_read_does_not_cover_row_locking()
    {
        var plain = Request(Select("CLIENTES"));
        var locking = Request(Analyses.Statement(StatementKind.Select, rowLocking: true, objects: "CLIENTES"));

        Assert.False(Matches(plain, locking));
        Assert.False(Matches(locking, plain));
    }

    [Fact]
    public void One_statement_does_not_cover_a_batch_of_the_same_statement()
    {
        Assert.False(Matches(Request(Update("CLIENTES")), Request(Update("CLIENTES"), Update("CLIENTES"))));
    }

    [Fact]
    public void A_batch_matches_statement_by_statement_not_by_the_union()
    {
        var granted = Request(Update("A"), Delete("B"));

        // Same kinds and same objects overall, but it deletes from A, which was never approved.
        Assert.False(Matches(granted, Request(Delete("A"), Update("B"))));
        Assert.False(Matches(granted, Request(Update("A"), Delete("B"), Delete("A"))));
        Assert.True(Matches(granted, Request(Delete("B"), Update("A"))));
    }

    [Fact]
    public void Scope_lists_the_operations_and_objects_for_display()
    {
        var scope = GrantScope.For(Request(Select("CLIENTES", "PEDIDOS"), Delete("pedidos")))!;

        Assert.Equal([StatementKind.Select, StatementKind.Delete], scope.Operations);
        Assert.Equal(["CLIENTES", "PEDIDOS"], scope.Objects);
        Assert.Equal(Client.ClientId, scope.ClientId);
    }

    [Fact]
    public void Reads_and_single_table_updates_and_deletes_from_a_registered_client_can_be_granted()
    {
        Assert.True(GrantScope.Supports(Request(Select("CLIENTES"))));
        Assert.True(GrantScope.Supports(Request(Select("CLIENTES", "PEDIDOS"))));
        Assert.True(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Select, rowLocking: true, objects: "CLIENTES"))));
        Assert.True(GrantScope.Supports(Request(Update("CLIENTES"))));
        Assert.True(GrantScope.Supports(Request(Delete("vendas.clientes", "VENDAS.CLIENTES"))));
        Assert.True(GrantScope.Supports(Request(Update("CLIENTES"), Delete("PEDIDOS"))));
    }

    [Fact]
    public void Anonymous_clients_and_statements_whose_objects_do_not_say_what_they_touch_cannot_be_granted()
    {
        var anonymous = new ClientContext { Name = "Anonymous" };
        Assert.False(GrantScope.Supports(Request(anonymous, "VENDAS_DEV", Update("CLIENTES"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Insert, objects: "CLIENTES"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Merge, objects: "CLIENTES"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Ddl, objects: "CLIENTES"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Execute, objects: "PROC"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.ProceduralBlock, objects: "CLIENTES"))));
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(StatementKind.Select, selectInto: true, objects: ["NOVA", "CLIENTES"]))));
        Assert.False(GrantScope.Supports(Request(Select("CLIENTES") with { UsesRemoteObjects = true })));
        Assert.False(GrantScope.Supports(Request(Update("CLIENTES") with { UsesRemoteObjects = true })));
        Assert.False(GrantScope.Supports(Request(Select())));
        Assert.False(GrantScope.Supports(Request(Update())));
        Assert.False(GrantScope.Supports(Request(Update("CLIENTES"), Analyses.Statement(StatementKind.Ddl, objects: "X"))));
        Assert.False(GrantScope.Supports(Request()));
    }

    [Fact]
    public void Writes_naming_more_than_one_object_cannot_be_granted()
    {
        // The list does not tell the target from the sources: "INSERT INTO A SELECT * FROM B" and
        // "WITH X AS (SELECT * FROM A) INSERT INTO B SELECT * FROM X" both report [A, B].
        Assert.False(GrantScope.Supports(Request(Update("CLIENTES", "PEDIDOS"))));
        Assert.False(GrantScope.Supports(Request(Delete("CLIENTES", "PEDIDOS"))));
    }

    [Theory]
    [InlineData(StatementKind.Update, "UPDATE TOP (5) CLIENTES SET ATIVO = 0 FROM PEDIDOS")]
    [InlineData(StatementKind.Delete, "DELETE top (5) CLIENTES FROM PEDIDOS")]
    [InlineData(StatementKind.Delete, "DELETE FROM ONLY CLIENTES")]
    public void Writes_whose_target_the_analyzer_may_miss_cannot_be_granted(StatementKind kind, string sql)
    {
        // The analyzer now lists the target too (WriteTargetTests); TOP and ONLY stay refused even if it did not.
        Assert.False(GrantScope.Supports(Request(Analyses.Statement(kind, sql, objects: "PEDIDOS"))));
    }
}
