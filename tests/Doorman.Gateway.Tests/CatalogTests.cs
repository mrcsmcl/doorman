namespace Doorman.Gateway.Tests;

using Doorman.Core;

/// <summary>list_connections, list_tables and describe_table.</summary>
public sealed class CatalogTests
{
    [Fact]
    public async Task List_connections_reports_operations_and_approval_names()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            name: "PROD",
            environment: EnvironmentKind.Production,
            permissions: GatewayFixture.Permissions(
                (SqlPermission.Insert, true),
                (SqlPermission.MultipleStatements, false)),
            rules: new ConnectionRules { RequireApprovalForReads = true }) with { Description = "Production", AiInstructions = "Orders tables start with ORD_." });

        var result = await fx.Gateway.ListConnectionsAsync(GatewayFixture.NewClient(), default);

        var summary = Assert.Single(result.Value!);
        Assert.Equal("PROD", summary.Name);
        Assert.Equal(EnvironmentKind.Production, summary.Environment);
        Assert.Equal("Production", summary.Description);
        Assert.Equal("Orders tables start with ORD_.", summary.Instructions);
        Assert.Equal(new[] { "SELECT", "INSERT", "MULTIPLE_STATEMENTS" }, summary.AllowedOperations);
        Assert.Equal(new[] { "SELECT", "INSERT" }, summary.ApprovalRequired);
    }

    [Fact]
    public async Task List_connections_orders_by_name_and_hides_disabled_and_foreign_connections()
    {
        var fx = new GatewayFixture();
        var beta = fx.AddConnection(GatewayFixture.NewProfile(name: "BETA"));
        fx.AddConnection(GatewayFixture.NewProfile(name: "ALPHA"));
        fx.AddConnection(GatewayFixture.NewProfile(name: "OFF", enabled: false));
        fx.AddConnection(GatewayFixture.NewProfile(name: "OTHER"));
        var client = GatewayFixture.NewClient("Cursor", beta.Id, fx.Connections.GetByName("ALPHA")!.Id);

        var result = await fx.Gateway.ListConnectionsAsync(client, default);

        Assert.Equal(new[] { "ALPHA", "BETA" }, result.Value!.Select(summary => summary.Name));
    }

    [Fact]
    public async Task List_connections_is_blocked_when_paused()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Control.Pause();

        var result = await fx.Gateway.ListConnectionsAsync(GatewayFixture.NewClient(), default);

        Assert.Equal(BlockReason.Paused, result.Reason);
        Assert.Equal(BlockReason.Paused, Assert.Single(fx.History.Entries).Reason);
    }

    [Fact]
    public async Task List_tables_filters_disallowed_schemas_and_blocked_tables()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules
        {
            AllowedSchemas = ["SALES"],
            BlockedTables = ["LOG_*"],
        });
        fx.Provider.Tables =
        [
            new TableInfo("SALES", "CLIENTES", "TABLE", "customers"),
            new TableInfo("HR", "FOLHA", "TABLE", null),
            new TableInfo("SALES", "LOG_ACESSO", "VIEW", null),
        ];

        var result = await fx.Gateway.ListTablesAsync(GatewayFixture.NewClient(), "VENDAS_DEV", null, "%", default);

        var table = Assert.Single(result.Value!);
        Assert.Equal("CLIENTES", table.Name);
        Assert.Equal(500, fx.Provider.ListCalls.Single().MaxResults);
        Assert.Equal("%", fx.Provider.ListCalls.Single().NameFilter);
        Assert.Equal("list_tables", Assert.Single(fx.History.Entries).Tool);
    }

    [Fact]
    public async Task Describe_blocked_table_is_refused_before_the_provider_is_called()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { BlockedTables = ["SALES.SECRET"] });

        var result = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.SECRET", default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(fx.Provider.DescribeCalls);
    }

    [Fact]
    public async Task Describe_of_a_table_in_a_disallowed_schema_is_refused()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"] });

        var result = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "HR.FOLHA", default);

        Assert.Equal(BlockReason.SchemaNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.DescribeCalls);
    }

    [Fact]
    public async Task Describe_of_an_unqualified_name_is_checked_against_the_schema_the_database_returned()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"] });
        fx.Provider.Description = Describe("HR", "FOLHA");

        var result = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "FOLHA", default);

        Assert.Equal(BlockReason.SchemaNotAllowed, result.Reason);
        Assert.Equal("HR.FOLHA", result.Detail);
    }

    [Fact]
    public async Task Describe_returns_the_table_when_allowed()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Provider.Description = Describe("SALES", "CLIENTES");

        var result = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.CLIENTES", default);

        Assert.True(result.IsSuccess);
        Assert.Equal("CLIENTES", result.Value!.Name);
        Assert.Equal(new[] { "SALES.CLIENTES" }, fx.Provider.DescribeCalls);
    }

    [Fact]
    public async Task Describe_of_a_missing_table_fails_with_the_fixed_message()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();

        var result = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "NOPE", default);

        Assert.Equal(RequestOutcome.Failed, result.Outcome);
        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Equal(
            "Table 'NOPE' was not found or is not visible to the database user.",
            result.Message);
    }

    [Fact]
    public async Task Metadata_calls_respect_the_connection_checks()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();

        var result = await fx.Gateway.ListTablesAsync(GatewayFixture.NewClient(), "missing", null, null, default);

        Assert.Equal(BlockReason.UnknownConnection, result.Reason);
        Assert.Empty(fx.Provider.ListCalls);
    }

    private static TableDescription Describe(string schema, string name) =>
        new() { Schema = schema, Name = name, Type = "TABLE" };
}
