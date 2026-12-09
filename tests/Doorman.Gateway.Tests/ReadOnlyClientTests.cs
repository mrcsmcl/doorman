namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>Clients marked read-only: only plain reads, whatever the connection allows.</summary>
public sealed class ReadOnlyClientTests
{
    private const string UpdateSql = "UPDATE T SET A = 1";
    private const string ReadSql = "SELECT * FROM T";

    private static ClientContext ReadOnlyClient() => GatewayFixture.NewClient("Cursor") with { ReadOnly = true };

    private static GatewayFixture WithUpdateConnection()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions((SqlPermission.Update, true))));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        return fx;
    }

    [Fact]
    public async Task Execute_sql_with_a_write_is_blocked_before_approval_and_execution()
    {
        var fx = WithUpdateConnection();

        var result = await fx.Gateway.ExecuteSqlAsync(ReadOnlyClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.ClientReadOnly, result.Reason);
        Assert.Empty(fx.Approvals.Pending);
        Assert.Empty(fx.Provider.Requests);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOutcome.Blocked, entry.Outcome);
        Assert.Equal(BlockReason.ClientReadOnly, entry.Reason);
        Assert.Equal("execute_sql", entry.Tool);
    }

    [Fact]
    public async Task The_same_write_from_a_normal_client_is_not_blocked_for_read_only()
    {
        var fx = WithUpdateConnection();
        var pending = GatewayFixture.WaitForRequest(fx.Approvals);

        var task = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        await pending;
        fx.Approvals.Resolve(fx.Approvals.Pending[0].Id, approved: false);
        var result = await task;

        Assert.NotEqual(BlockReason.ClientReadOnly, result.Reason);
    }

    [Fact]
    public async Task Execute_sql_with_a_select_runs()
    {
        var fx = WithUpdateConnection();

        var result = await fx.Gateway.ExecuteSqlAsync(ReadOnlyClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.True(result.IsSuccess);
        Assert.True(Assert.Single(fx.Provider.Requests).ReadOnly);
    }

    [Fact]
    public async Task Run_query_runs()
    {
        var fx = WithUpdateConnection();

        var result = await fx.Gateway.RunQueryAsync(ReadOnlyClient(), "VENDAS_DEV", ReadSql, null, default);

        Assert.True(result.IsSuccess);
        Assert.Single(fx.Provider.Requests);
    }

    [Fact]
    public async Task List_connections_shows_only_select_to_a_read_only_client()
    {
        var fx = WithUpdateConnection();
        fx.AddConnection(GatewayFixture.NewProfile(
            name: "ESTOQUE_HML",
            permissions: GatewayFixture.Permissions((SqlPermission.Insert, true)),
            rules: new ConnectionRules { RequireApprovalForReads = true }));

        var readOnly = await fx.Gateway.ListConnectionsAsync(ReadOnlyClient(), default);
        var normal = await fx.Gateway.ListConnectionsAsync(GatewayFixture.NewClient(), default);

        var stock = readOnly.Value!.Single(summary => summary.Name == "ESTOQUE_HML");
        Assert.Equal(new[] { "SELECT" }, stock.AllowedOperations);
        Assert.Equal(new[] { "SELECT" }, stock.ApprovalRequired);
        var sales = readOnly.Value!.Single(summary => summary.Name == "VENDAS_DEV");
        Assert.Equal(new[] { "SELECT" }, sales.AllowedOperations);
        Assert.Empty(sales.ApprovalRequired);

        var normalStock = normal.Value!.Single(summary => summary.Name == "ESTOQUE_HML");
        Assert.Equal(new[] { "SELECT", "INSERT" }, normalStock.AllowedOperations);
        Assert.Equal(new[] { "SELECT", "INSERT" }, normalStock.ApprovalRequired);
    }
}
