namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>explain_query: same checks as run_query, no approval, never executes.</summary>
public sealed class ExplainQueryTests
{
    private const string SelectSql = "SELECT * FROM CLIENTES";

    private static GatewayFixture WithPlan()
    {
        var fx = new GatewayFixture();
        fx.Provider.Plan = new QueryResult
        {
            Columns = [new ColumnInfo("PLAN", "TEXT")],
            Rows = [new object?[] { "SELECT STATEMENT" }, new object?[] { "  TABLE ACCESS FULL CLIENTES" }],
        };
        return fx;
    }

    [Fact]
    public async Task Plain_select_returns_the_plan_and_is_recorded_as_explain_query()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql, "CLIENTES"));

        var result = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", SelectSql, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value!.Rows.Count);
        Assert.Equal([SelectSql], fx.Provider.ExplainCalls);
        Assert.Empty(fx.Provider.Requests);

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal("explain_query", entry.Tool);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(2, entry.RowCount);
    }

    [Fact]
    public async Task Never_asks_for_approval_even_when_reads_require_it()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { RequireApprovalForReads = true });
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql, "CLIENTES"));
        var requested = false;
        fx.Approvals.Requested += (_, _) => requested = true;

        var result = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", SelectSql, default);

        Assert.True(result.IsSuccess);
        Assert.False(requested);
    }

    [Fact]
    public async Task Update_is_refused()
    {
        var fx = WithPlan();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, false))));
        const string sql = "UPDATE T SET A = 1";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Update, sql, objects: "T")));

        var result = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, result.Reason);
        Assert.Contains("explain_query", result.Message);
        Assert.Empty(fx.Provider.ExplainCalls);
        Assert.Equal("explain_query", Assert.Single(fx.History.Entries).Tool);
    }

    [Fact]
    public async Task Two_statements_are_refused()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection();
        const string sql = "SELECT 1 FROM DUAL; SELECT 2 FROM DUAL";
        fx.Analyzer.Register(sql, Analyses.Of(
            Analyses.Statement(StatementKind.Select, "SELECT 1 FROM DUAL"),
            Analyses.Statement(StatementKind.Select, "SELECT 2 FROM DUAL")));

        var result = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, result.Reason);
        Assert.Empty(fx.Provider.ExplainCalls);
    }

    [Fact]
    public async Task Select_for_update_is_refused()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection();
        const string sql = "SELECT * FROM T FOR UPDATE";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Select, sql, rowLocking: true, objects: "T")));

        var result = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, default);

        Assert.False(result.IsSuccess);
        Assert.Empty(fx.Provider.ExplainCalls);
    }

    [Fact]
    public async Task Blocked_table_and_schema_rules_apply()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { BlockedTables = ["SECRET"], AllowedSchemas = ["SALES"] });
        fx.Analyzer.Register("q1", Analyses.Read("q1", "SALES.SECRET"));
        fx.Analyzer.Register("q2", Analyses.Read("q2", "HR.PAYROLL"));

        var blocked = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q1", default);
        Assert.Equal(BlockReason.TableBlocked, blocked.Reason);

        var schema = await fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q2", default);
        Assert.Equal(BlockReason.SchemaNotAllowed, schema.Reason);

        Assert.Empty(fx.Provider.ExplainCalls);
    }

    [Fact]
    public async Task Read_only_client_may_explain_a_select()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql, "CLIENTES"));
        var client = GatewayFixture.NewClient() with { ReadOnly = true };

        Assert.True((await fx.Gateway.ExplainQueryAsync(client, "VENDAS_DEV", SelectSql, default)).IsSuccess);
    }

    [Fact]
    public async Task Locked_vault_paused_gateway_and_disabled_connection_behave_like_run_query()
    {
        var fx = WithPlan();
        fx.AddConnection(GatewayFixture.NewProfile(enabled: false));
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql, "CLIENTES"));
        var client = GatewayFixture.NewClient();

        var disabled = await fx.Gateway.ExplainQueryAsync(client, "VENDAS_DEV", SelectSql, default);
        Assert.Equal(BlockReason.ConnectionDisabled, disabled.Reason);

        var unknown = await fx.Gateway.ExplainQueryAsync(client, "missing", SelectSql, default);
        Assert.Equal(BlockReason.UnknownConnection, unknown.Reason);

        fx.Control.Pause();
        var paused = await fx.Gateway.ExplainQueryAsync(client, "VENDAS_DEV", SelectSql, default);
        Assert.Equal(BlockReason.Paused, paused.Reason);

        fx.Vault.State = VaultState.Locked;
        var locked = await fx.Gateway.ExplainQueryAsync(client, "VENDAS_DEV", SelectSql, default);
        Assert.Equal(BlockReason.VaultLocked, locked.Reason);

        Assert.Empty(fx.Provider.ExplainCalls);
        Assert.All(fx.History.Entries, entry => Assert.Equal("explain_query", entry.Tool));
    }

    [Fact]
    public async Task Cancelled_token_during_the_call_is_reported_as_cancelled()
    {
        var fx = WithPlan();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql, "CLIENTES"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => fx.Gateway.ExplainQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", SelectSql, cts.Token));
    }
}