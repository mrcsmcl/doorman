namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>list_saved_queries and run_saved_query: lookup, parameter binding, analysis, rules and approval.</summary>
public sealed class SavedQueryTests
{
    private const string Sql = "SELECT NOME FROM CLIENTES WHERE ID = :CLIENTE_ID";
    private const string UpdateSql = "UPDATE CLIENTES SET ATIVO = 0 WHERE ID = :CLIENTE_ID";

    private static readonly SavedQueryParameter IdParameter = new()
    {
        Name = "CLIENTE_ID",
        Type = SavedQueryParameterType.Number,
    };

    private static SavedQuery NewQuery(
        GatewayFixture fx,
        ConnectionProfile profile,
        string sql = Sql,
        string name = "CLIENTE_POR_ID",
        IReadOnlyList<SavedQueryParameter>? parameters = null,
        bool skipApproval = false,
        byte[]? approvedHash = null) =>
        new()
        {
            Name = name,
            Description = "Um cliente",
            ConnectionId = profile.Id,
            Sql = sql,
            Parameters = parameters ?? [IdParameter],
            SkipApproval = skipApproval,
            ApprovedSqlHash = approvedHash,
        };

    private static (GatewayFixture Fx, ConnectionProfile Profile, SavedQuery Query) Setup(
        ConnectionRules? rules = null,
        PermissionSet? permissions = null,
        string sql = Sql,
        StatementKind kind = StatementKind.Select,
        bool skipApproval = false,
        bool hashed = true,
        IReadOnlyList<SavedQueryParameter>? parameters = null)
    {
        var fx = new GatewayFixture();
        var profile = fx.AddConnection(GatewayFixture.NewProfile(permissions: permissions, rules: rules));
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(kind, sql, objects: "CLIENTES")));
        var query = NewQuery(
            fx, profile, sql, parameters: parameters, skipApproval: skipApproval,
            approvedHash: skipApproval && hashed ? SavedQueryBinder.HashSql(sql) : null);
        fx.SavedQueries.Save(query);
        return (fx, profile, query);
    }

    private static IReadOnlyDictionary<string, object?> Args(params (string Name, object? Value)[] values) =>
        values.ToDictionary(pair => pair.Name, pair => pair.Value);

    [Fact]
    public async Task List_returns_only_queries_of_usable_connections_and_never_the_sql()
    {
        var fx = new GatewayFixture();
        var open = fx.AddConnection(GatewayFixture.NewProfile("VENDAS_DEV"));
        var other = fx.AddConnection(GatewayFixture.NewProfile("ESTOQUE_HML"));
        var off = fx.AddConnection(GatewayFixture.NewProfile("FINANCEIRO_DEV", enabled: false));
        fx.SavedQueries.Save(NewQuery(fx, open, name: "B_QUERY"));
        fx.SavedQueries.Save(NewQuery(fx, other, name: "A_QUERY"));
        fx.SavedQueries.Save(NewQuery(fx, off, name: "C_QUERY"));

        var all = await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient(), null, default);
        var limited = await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient("Cursor", open.Id), null, default);
        var filtered = await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient(), "estoque_hml", default);

        Assert.Equal(["A_QUERY", "B_QUERY"], all.Value!.Select(q => q.Name));
        Assert.Equal("ESTOQUE_HML", all.Value![0].ConnectionName);
        Assert.Equal("CLIENTE_ID", Assert.Single(all.Value![0].Parameters).Name);
        Assert.Equal(["B_QUERY"], limited.Value!.Select(q => q.Name));
        Assert.Equal(["A_QUERY"], filtered.Value!.Select(q => q.Name));
        Assert.All(fx.History.Entries, entry => Assert.Equal("list_saved_queries", entry.Tool));
        Assert.All(fx.History.Entries, entry => Assert.Null(entry.EncryptedSql));
    }

    [Fact]
    public async Task List_refuses_an_unknown_disabled_or_forbidden_connection()
    {
        var fx = new GatewayFixture();
        var allowed = fx.AddConnection(GatewayFixture.NewProfile("VENDAS_DEV"));
        fx.AddConnection(GatewayFixture.NewProfile("ESTOQUE_HML"));
        fx.AddConnection(GatewayFixture.NewProfile("FINANCEIRO_DEV", enabled: false));
        var client = GatewayFixture.NewClient("Cursor", allowed.Id);

        var unknown = await fx.Gateway.ListSavedQueriesAsync(client, "NADA", default);
        var forbidden = await fx.Gateway.ListSavedQueriesAsync(client, "ESTOQUE_HML", default);
        var disabled = await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient(), "FINANCEIRO_DEV", default);

        Assert.Equal(BlockReason.UnknownConnection, unknown.Reason);
        Assert.Equal(BlockReason.ClientNotAllowed, forbidden.Reason);
        Assert.Equal(BlockReason.ConnectionDisabled, disabled.Reason);
    }

    [Fact]
    public async Task List_is_blocked_when_paused_or_locked()
    {
        var fx = new GatewayFixture();
        fx.Control.Pause();
        Assert.Equal(BlockReason.Paused, (await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient(), null, default)).Reason);

        fx.Control.Resume();
        fx.Vault.Lock();
        Assert.Equal(BlockReason.VaultLocked, (await fx.Gateway.ListSavedQueriesAsync(GatewayFixture.NewClient(), null, default)).Reason);
    }

    [Fact]
    public async Task Run_binds_typed_parameters_and_records_the_tool_without_the_values()
    {
        var (fx, _, _) = Setup(parameters:
        [
            IdParameter,
            new SavedQueryParameter { Name = "NOME", Type = SavedQueryParameterType.Text },
            new SavedQueryParameter { Name = "DESDE", Type = SavedQueryParameterType.Date },
            new SavedQueryParameter { Name = "VALOR", Type = SavedQueryParameterType.Number },
        ]);
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Select, Result = new QueryResult { Rows = [new object?[] { "Ana" }] } }],
        };

        var result = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(),
            "cliente_por_id",
            Args(("CLIENTE_ID", "42"), ("NOME", "SEGREDO-DO-USUARIO"), ("DESDE", "2026-01-31"), ("VALOR", 1.5)),
            default);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(fx.Provider.Requests);
        Assert.True(request.ReadOnly);
        Assert.Equal(Sql, Assert.Single(request.Statements).Text);
        Assert.Equal(42L, request.Parameters["CLIENTE_ID"]);
        Assert.Equal("SEGREDO-DO-USUARIO", request.Parameters["NOME"]);
        Assert.Equal(new DateTime(2026, 1, 31), request.Parameters["DESDE"]);
        Assert.Equal(1.5m, request.Parameters["VALOR"]);

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal("run_saved_query", entry.Tool);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(1, entry.RowCount);
        Assert.Equal(Sql, fx.Vault.Decrypt(entry.EncryptedSql!));
    }

    [Fact]
    public async Task Run_uses_the_default_for_an_omitted_parameter_and_null_for_an_optional_one()
    {
        var (fx, _, _) = Setup(parameters:
        [
            new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Number, DefaultValue = "7" },
            new SavedQueryParameter { Name = "NOME", Type = SavedQueryParameterType.Text, Required = false },
        ]);

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(), default);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(fx.Provider.Requests);
        Assert.Equal(7L, request.Parameters["CLIENTE_ID"]);
        Assert.Null(request.Parameters["NOME"]);
    }

    [Fact]
    public async Task Run_refuses_a_missing_required_parameter_before_the_provider()
    {
        var (fx, _, _) = Setup();

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(), default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.SavedQueryInvalid, result.Reason);
        Assert.Contains("CLIENTE_ID", result.Message);
        Assert.Empty(fx.Provider.Requests);
        Assert.Equal(BlockReason.SavedQueryInvalid, Assert.Single(fx.History.Entries).Reason);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData(true)]
    public async Task Run_refuses_a_number_parameter_of_the_wrong_type(object value)
    {
        var (fx, _, _) = Setup();

        var result = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", value)), default);

        Assert.Equal(BlockReason.SavedQueryInvalid, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Theory]
    [InlineData(15)]
    [InlineData("31/01/2026")]
    [InlineData("2026-13-40")]
    public async Task Run_refuses_a_date_parameter_of_the_wrong_type(object value)
    {
        var (fx, _, _) = Setup(parameters: [new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Date }]);

        var result = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", value)), default);

        Assert.Equal(BlockReason.SavedQueryInvalid, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_refuses_text_that_is_not_a_string_and_undeclared_parameters()
    {
        var (fx, _, _) = Setup(parameters: [new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Text }]);

        var number = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 5)), default);
        var extra = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", "x"), ("OUTRO", "y")), default);

        Assert.Equal(BlockReason.SavedQueryInvalid, number.Reason);
        Assert.Equal(BlockReason.SavedQueryInvalid, extra.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_of_an_unknown_query_or_one_on_a_forbidden_connection_looks_the_same()
    {
        var (fx, profile, _) = Setup();
        var stranger = GatewayFixture.NewClient("Cursor", Guid.NewGuid());

        var unknown = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "NADA", Args(), default);
        var forbidden = await fx.Gateway.RunSavedQueryAsync(stranger, "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        Assert.Equal(BlockReason.SavedQueryInvalid, unknown.Reason);
        Assert.Equal(BlockReason.SavedQueryInvalid, forbidden.Reason);
        Assert.DoesNotContain(profile.Name, forbidden.Message);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Run_is_blocked_when_paused_locked_or_the_connection_is_disabled()
    {
        var (fx, _, _) = Setup();
        var client = GatewayFixture.NewClient();
        var args = Args(("CLIENTE_ID", 1));

        fx.Control.Pause();
        Assert.Equal(BlockReason.Paused, (await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default)).Reason);
        fx.Control.Resume();

        var disabledFx = new GatewayFixture();
        var disabled = disabledFx.AddConnection(GatewayFixture.NewProfile(enabled: false));
        disabledFx.SavedQueries.Save(NewQuery(disabledFx, disabled));
        Assert.Equal(
            BlockReason.ConnectionDisabled,
            (await disabledFx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default)).Reason);

        fx.Vault.Lock();
        Assert.Equal(BlockReason.VaultLocked, (await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default)).Reason);
    }

    [Fact]
    public async Task The_saved_sql_is_analysed_again_on_every_run()
    {
        var (fx, _, query) = Setup();
        var client = GatewayFixture.NewClient();
        var args = Args(("CLIENTE_ID", 1));
        Assert.True((await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default)).IsSuccess);

        // The SQL changes in storage and now touches a table the connection blocks.
        const string Changed = "SELECT * FROM SEGREDOS WHERE ID = :CLIENTE_ID";
        var blockedFx = new GatewayFixture();
        var blocked = blockedFx.AddConnection(GatewayFixture.NewProfile(rules: new ConnectionRules { BlockedTables = ["SEGREDOS"] }));
        blockedFx.Analyzer.Register(Changed, Analyses.Of(Analyses.Statement(StatementKind.Select, Changed, objects: "SEGREDOS")));
        blockedFx.SavedQueries.Save(NewQuery(blockedFx, blocked, Changed));

        var refused = await blockedFx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default);

        Assert.Equal(BlockReason.TableBlocked, refused.Reason);
        Assert.Empty(blockedFx.Provider.Requests);

        // And SQL the analyzer rejects is refused too.
        fx.SavedQueries.Save(query with { Sql = "NOT SQL AT ALL" });
        var invalid = await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", args, default);
        Assert.Equal(BlockReason.ParseError, invalid.Reason);
        Assert.Single(fx.Provider.Requests);
    }

    [Fact]
    public async Task A_read_only_client_cannot_run_a_saved_write()
    {
        var (fx, _, _) = Setup(
            sql: UpdateSql,
            kind: StatementKind.Update,
            permissions: GatewayFixture.Permissions((SqlPermission.Update, false)));
        var client = GatewayFixture.NewClient("Cursor") with { ReadOnly = true };

        var result = await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.ClientReadOnly, result.Reason);
        Assert.Empty(fx.Approvals.Pending);
        Assert.Empty(fx.Provider.Requests);
        Assert.Equal("run_saved_query", Assert.Single(fx.History.Entries).Tool);
    }

    [Fact]
    public async Task A_saved_write_needs_the_connection_permission()
    {
        var (fx, _, _) = Setup(sql: UpdateSql, kind: StatementKind.Update);

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        Assert.Equal(BlockReason.PermissionDenied, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task A_saved_write_runs_in_a_write_transaction_after_approval()
    {
        var (fx, _, _) = Setup(
            sql: UpdateSql,
            kind: StatementKind.Update,
            permissions: GatewayFixture.Permissions((SqlPermission.Update, true)));
        var pending = GatewayFixture.WaitForRequest(fx.Approvals);

        var task = fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);
        var request = await pending;
        Assert.Equal(UpdateSql, request.Sql);
        fx.Approvals.Resolve(request.Id, approved: true);
        var result = await task;

        Assert.True(result.IsSuccess);
        var executed = Assert.Single(fx.Provider.Requests);
        Assert.False(executed.ReadOnly);
        Assert.Equal(1L, executed.Parameters["CLIENTE_ID"]);
    }

    [Fact]
    public async Task Approval_is_asked_for_reads_that_need_it_and_denial_stops_the_run()
    {
        var (fx, _, _) = Setup(rules: new ConnectionRules { RequireApprovalForReads = true });
        var pending = GatewayFixture.WaitForRequest(fx.Approvals);

        var task = fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);
        var request = await pending;
        fx.Approvals.Resolve(request.Id, approved: false);
        var result = await task;

        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Skip_approval_runs_without_asking_while_the_sql_is_the_approved_one()
    {
        var (fx, _, _) = Setup(rules: new ConnectionRules { RequireApprovalForReads = true }, skipApproval: true);

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        Assert.True(result.IsSuccess);
        Assert.Empty(fx.Approvals.Pending);
        Assert.Single(fx.Provider.Requests);
    }

    [Fact]
    public async Task Skip_approval_stops_working_when_the_sql_changes()
    {
        var (fx, profile, query) = Setup(rules: new ConnectionRules { RequireApprovalForReads = true }, skipApproval: true);
        const string Changed = "SELECT NOME, CPF FROM CLIENTES WHERE ID = :CLIENTE_ID";
        fx.Analyzer.Register(Changed, Analyses.Of(Analyses.Statement(StatementKind.Select, Changed, objects: "CLIENTES")));
        // The flag is still on and the stored hash is the one of the old SQL.
        fx.SavedQueries.Save(query with { Sql = Changed });
        var pending = GatewayFixture.WaitForRequest(fx.Approvals);

        var task = fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);
        var request = await pending;
        Assert.Equal(Changed, request.Sql);
        fx.Approvals.Resolve(request.Id, approved: false);

        Assert.Equal(BlockReason.ApprovalDenied, (await task).Reason);
        Assert.Empty(fx.Provider.Requests);
        Assert.Equal(profile.Name, request.ConnectionName);
    }

    [Fact]
    public async Task Skip_approval_without_a_recorded_hash_does_not_count()
    {
        var (fx, _, _) = Setup(rules: new ConnectionRules { RequireApprovalForReads = true }, skipApproval: true, hashed: false);
        var pending = GatewayFixture.WaitForRequest(fx.Approvals);

        var task = fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);
        var request = await pending;
        fx.Approvals.Resolve(request.Id, approved: false);

        Assert.Equal(BlockReason.ApprovalDenied, (await task).Reason);
    }

    [Fact]
    public async Task Skip_approval_does_not_lift_the_other_rules()
    {
        var (fx, _, _) = Setup(
            sql: UpdateSql, kind: StatementKind.Update, skipApproval: true,
            permissions: GatewayFixture.Permissions((SqlPermission.Update, true)));
        var client = GatewayFixture.NewClient("Cursor") with { ReadOnly = true };

        var result = await fx.Gateway.RunSavedQueryAsync(client, "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        Assert.Equal(BlockReason.ClientReadOnly, result.Reason);
    }

    [Fact]
    public async Task Run_masks_columns_like_execute_sql()
    {
        var (fx, _, _) = Setup();
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Select,
                    Result = new QueryResult
                    {
                        Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("CPF", "TEXT")],
                        Rows = [new object?[] { 1L, "12345678900" }],
                    },
                },
            ],
        };

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        var rows = Assert.Single(result.Value!.Statements).Result!;
        Assert.Equal(1L, rows.Rows[0][0]);
        Assert.Equal("***", rows.Rows[0][1]);
        Assert.Equal(["CPF"], rows.MaskedColumns);
    }

    [Fact]
    public async Task Run_masks_by_content_like_execute_sql()
    {
        var (fx, _, _) = Setup(rules: new ConnectionRules { MaskedValueKinds = SensitiveValueKind.Email });
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Select,
                    Result = new QueryResult
                    {
                        Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("OBS", "TEXT")],
                        Rows = [new object?[] { 1L, "contato fulano@exemplo.test" }],
                    },
                },
            ],
        };

        var result = await fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CLIENTE_POR_ID", Args(("CLIENTE_ID", 1)), default);

        var rows = Assert.Single(result.Value!.Statements).Result!;
        Assert.Equal(1L, rows.Rows[0][0]);
        Assert.DoesNotContain("exemplo", (string)rows.Rows[0][1]!, StringComparison.Ordinal);
        Assert.Contains("***@***", (string)rows.Rows[0][1]!, StringComparison.Ordinal);
        Assert.Contains("OBS", rows.MaskedColumns);
    }

    [Fact]
    public void The_binder_hash_is_stable_and_tied_to_the_text()
    {
        var query = new SavedQuery { Name = "Q", Sql = "SELECT 1", SkipApproval = true, ApprovedSqlHash = SavedQueryBinder.HashSql("SELECT 1") };

        Assert.True(SavedQueryBinder.SkipsApproval(query));
        Assert.False(SavedQueryBinder.SkipsApproval(query with { Sql = "SELECT 1 " }));
        Assert.False(SavedQueryBinder.SkipsApproval(query with { SkipApproval = false }));
        Assert.False(SavedQueryBinder.SkipsApproval(query with { ApprovedSqlHash = null }));
    }
}
