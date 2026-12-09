namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>One test per pipeline step outcome (docs/PLAN.md section 8), checked in order.</summary>
public sealed class PipelineTests
{
    private const string SelectSql = "SELECT 1 FROM DUAL";

    [Fact]
    public async Task Locked_vault_wins_over_pause_and_unknown_connection()
    {
        var fx = new GatewayFixture();
        fx.Vault.State = VaultState.Locked;
        fx.Control.Pause();

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "missing", SelectSql, null, default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.VaultLocked, result.Reason);
        Assert.Equal("Doorman is locked. Ask the user to unlock it.", result.Message);
    }

    [Fact]
    public async Task Pause_wins_over_unknown_connection()
    {
        var fx = new GatewayFixture();
        fx.Control.Pause();

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "missing", SelectSql, null, default);

        Assert.Equal(BlockReason.Paused, result.Reason);
    }

    [Fact]
    public async Task Unknown_connection_is_blocked()
    {
        var fx = new GatewayFixture();

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "missing", SelectSql, null, default);

        Assert.Equal(BlockReason.UnknownConnection, result.Reason);
        Assert.Contains("list_connections", result.Message);
    }

    [Fact]
    public async Task Connection_names_are_case_insensitive()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection("VENDAS_DEV");
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "vendas_dev", SelectSql, null, default);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Disabled_connection_is_blocked()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(enabled: false));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", SelectSql, null, default);

        Assert.Equal(BlockReason.ConnectionDisabled, result.Reason);
    }

    [Fact]
    public async Task Connection_enabled_until_a_past_moment_is_disabled()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(enabledUntil: GatewayFixture.Start.AddMinutes(-1)));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", SelectSql, null, default);

        Assert.Equal(BlockReason.ConnectionDisabled, result.Reason);
    }

    [Fact]
    public async Task Client_restricted_to_another_connection_is_blocked()
    {
        var fx = new GatewayFixture();
        var allowed = fx.AddReadOnlyConnection("ALLOWED");
        fx.AddReadOnlyConnection("OTHER");
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient("Cursor", Guid.NewGuid()), "OTHER", SelectSql, null, default);

        Assert.Equal(BlockReason.ClientNotAllowed, result.Reason);

        var permitted = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient("Cursor", allowed.Id), "ALLOWED", SelectSql, null, default);
        Assert.True(permitted.IsSuccess);
    }

    [Fact]
    public async Task Rate_limit_allows_30_requests_then_blocks_until_the_window_slides()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register(SelectSql, Analyses.Read(SelectSql));
        var client = GatewayFixture.NewClient();

        for (var i = 0; i < 30; i++)
        {
            Assert.True((await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", SelectSql, null, default)).IsSuccess);
        }

        var blocked = await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", SelectSql, null, default);
        Assert.Equal(BlockReason.RateLimited, blocked.Reason);

        fx.Time.Advance(TimeSpan.FromSeconds(60));

        Assert.True((await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", SelectSql, null, default)).IsSuccess);
    }

    [Fact]
    public async Task Analyzer_parse_error_is_reported_with_its_message()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Analyzer.Register("SELEC", Analyses.Invalid("Unexpected token near 'SELEC'.", BlockReason.ParseError));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SELEC", null, default);

        Assert.Equal(BlockReason.ParseError, result.Reason);
        Assert.Equal("Unexpected token near 'SELEC'.", result.Message);
    }

    [Fact]
    public async Task Transaction_control_is_never_allowed()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions()));
        fx.Analyzer.Register("COMMIT", Analyses.Of(Analyses.Statement(StatementKind.TransactionControl, "COMMIT")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "COMMIT", null, default);

        Assert.Equal(BlockReason.StatementNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_query_rejects_two_statements()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        const string sql = "SELECT 1 FROM DUAL; SELECT 2 FROM DUAL";
        fx.Analyzer.Register(sql, Analyses.Of(
            Analyses.Statement(StatementKind.Select, "SELECT 1 FROM DUAL"),
            Analyses.Statement(StatementKind.Select, "SELECT 2 FROM DUAL")));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_query_rejects_an_update()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Update, false))));
        const string sql = "UPDATE T SET A = 1";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Update, sql, objects: "T")));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, result.Reason);
        Assert.Contains("execute_sql", result.Message);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_query_rejects_select_for_update()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.RowLocking, false))));
        const string sql = "SELECT * FROM T FOR UPDATE";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Select, sql, rowLocking: true, objects: "T")));

        var result = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Allowed_schema_rule_blocks_other_schemas_and_passes_unqualified_names()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"] });
        fx.Analyzer.Register("q1", Analyses.Read("q1", "HR.PAYROLL"));
        fx.Analyzer.Register("q2", Analyses.Read("q2", "CLIENTES"));
        fx.Analyzer.Register("q3", Analyses.Read("q3", "SALES.CLIENTES"));

        var blocked = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q1", null, default);
        Assert.Equal(BlockReason.SchemaNotAllowed, blocked.Reason);
        Assert.Equal("HR.PAYROLL", blocked.Detail);

        Assert.True((await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q2", null, default)).IsSuccess);
        Assert.True((await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q3", null, default)).IsSuccess);
    }

    [Fact]
    public async Task Blocked_table_is_refused_with_its_name()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { BlockedTables = ["SECRET", "LOG_*"] });
        fx.Analyzer.Register("q", Analyses.Read("q", "DB.SALES.SECRET"));
        fx.Analyzer.Register("r", Analyses.Read("r", "LOG_ACESSO"));

        var first = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "q", null, default);
        Assert.Equal(BlockReason.TableBlocked, first.Reason);
        Assert.Equal("DB.SALES.SECRET", first.Detail);

        var second = await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "r", null, default);
        Assert.Equal(BlockReason.TableBlocked, second.Reason);
    }

    [Fact]
    public async Task Ddl_with_other_statements_is_refused()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: GatewayFixture.Permissions((SqlPermission.Ddl, false))));
        const string sql = "CREATE TABLE X (A INT); SELECT 1";
        fx.Analyzer.Register(sql, Analyses.Of(
            Analyses.Statement(StatementKind.Ddl, "CREATE TABLE X (A INT)"),
            Analyses.Statement(StatementKind.Select, "SELECT 1")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.DdlMustBeAlone, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Missing_permission_is_reported_with_its_name_and_how_to_enable_it()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        const string sql = "UPDATE T SET A = 1";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Update, sql, objects: "T")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.PermissionDenied, result.Reason);
        Assert.Equal("Update", result.Detail);
        Assert.Equal(
            "UPDATE is not allowed on connection 'VENDAS_DEV'. The user can enable it in Doorman, screen Permissões.",
            result.Message);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Pipeline_order_puts_permission_before_approval()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions((SqlPermission.Delete, true)),
            rules: new ConnectionRules { BlockedTables = ["T"] }));
        const string sql = "DELETE FROM T";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(StatementKind.Delete, sql, objects: "T")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(fx.Approvals.Pending);
    }
}
