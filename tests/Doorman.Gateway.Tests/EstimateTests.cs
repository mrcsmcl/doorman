namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>
/// Row limit of reads: run_query, and execute_sql and saved queries that only read, ask for approval when the estimate is above the
/// connection's limit, or without an estimate when the connection says so.
/// </summary>
public sealed class EstimateTests
{
    private const string ReadSql = "SELECT * FROM CLIENTES";
    private const string OtherReadSql = "SELECT NOME FROM CLIENTES";
    private const string UpdateSql = "UPDATE CLIENTES SET ATIVO = 0";
    private const string TwoReadsSql = "SELECT 1; SELECT 2";
    private const long Limit = 1000;

    private static readonly ConnectionRules Limited = new() { MaxEstimatedRows = Limit };

    private static readonly ConnectionRules LimitedAskOnFailure =
        Limited with { EstimateFailureAction = EstimateFailureAction.AskApproval };

    private static GatewayFixture Arrange(
        ConnectionRules? rules = null, long? estimate = null, DatabaseKind kind = DatabaseKind.Oracle)
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions((SqlPermission.Update, false), (SqlPermission.MultipleStatements, false)),
            rules: rules ?? Limited) with
        { Kind = kind });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "CLIENTES"));
        fx.Analyzer.Register(OtherReadSql, Analyses.Read(OtherReadSql, "CLIENTES"));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "CLIENTES")));
        fx.Analyzer.Register(TwoReadsSql, Analyses.Of(
            Analyses.Statement(StatementKind.Select, "SELECT 1"), Analyses.Statement(StatementKind.Select, "SELECT 2")));
        fx.Provider.OnEstimate = (_, _) => Task.FromResult(estimate);
        return fx;
    }

    /// <summary>Answers every question at once and returns the requests asked.</summary>
    private static List<ApprovalRequest> Answer(GatewayFixture fx, bool approve, TimeSpan? grantFor = null)
    {
        var asked = new List<ApprovalRequest>();
        fx.Approvals.Requested += (_, request) =>
        {
            asked.Add(request);
            fx.Approvals.Resolve(request.Id, approve, grantFor);
        };
        return asked;
    }

    private static Task<GatewayResult<QueryResult>> Run(
        GatewayFixture fx, ClientContext? client = null, string sql = ReadSql, CancellationToken token = default) =>
        fx.Gateway.RunQueryAsync(client ?? GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, token);

    private static void SaveQuery(
        GatewayFixture fx, string sql, bool skipApproval = false, params SavedQueryParameter[] parameters) =>
        fx.SavedQueries.Save(new SavedQuery
        {
            Name = "CONSULTA",
            ConnectionId = fx.Connections.GetByName("VENDAS_DEV")!.Id,
            Sql = sql,
            Parameters = parameters,
            SkipApproval = skipApproval,
            ApprovedSqlHash = skipApproval ? SavedQueryBinder.HashSql(sql) : null,
        });

    private static Task<GatewayResult<ExecutionResult>> RunSaved(
        GatewayFixture fx, Dictionary<string, object?>? parameters = null) =>
        fx.Gateway.RunSavedQueryAsync(GatewayFixture.NewClient(), "CONSULTA", parameters ?? [], default);

    [Fact]
    public async Task The_limit_is_off_by_default_and_then_nothing_is_estimated()
    {
        var fx = Arrange(new ConnectionRules(), estimate: long.MaxValue);
        var asked = Answer(fx, approve: false);

        Assert.True((await Run(fx)).IsSuccess);

        Assert.Empty(asked);
        Assert.Empty(fx.Provider.EstimateCalls);
        Assert.Null(Assert.Single(fx.History.Entries).EstimatedRows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Limit)]
    public async Task Up_to_the_limit_it_runs_without_asking_and_history_keeps_the_estimate(long estimate)
    {
        var fx = Arrange(estimate: estimate);
        var asked = Answer(fx, approve: false);

        Assert.True((await Run(fx)).IsSuccess);

        Assert.Empty(asked);
        Assert.Equal([(ReadSql, QueryGateway.EstimateTimeoutSeconds)], fx.Provider.EstimateCalls);
        Assert.Equal(estimate, Assert.Single(fx.History.Entries).EstimatedRows);
        Assert.Empty(fx.Activity.Running);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Above_the_limit_it_asks_with_the_estimate_whatever_the_failure_setting(bool approve)
    {
        var fx = Arrange(estimate: Limit + 1);
        var asked = Answer(fx, approve);

        var result = await Run(fx);

        Assert.Equal(Limit + 1, Assert.Single(asked).EstimatedRows);
        Assert.False(asked[0].EstimateFailed);
        Assert.Equal(approve, result.IsSuccess);
        Assert.Equal(approve ? null : BlockReason.ApprovalDenied, result.Reason);
        Assert.Equal(approve ? 1 : 0, fx.Provider.Requests.Count);
        Assert.Equal(Limit + 1, Assert.Single(fx.History.Entries).EstimatedRows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_an_estimate_the_connection_setting_decides(bool throws)
    {
        foreach (var rules in new[] { Limited, LimitedAskOnFailure })
        {
            var fx = Arrange(rules);
            if (throws)
            {
                fx.Provider.OnEstimate = null;
            }

            var asked = Answer(fx, approve: false);

            var result = await Run(fx);

            var asks = rules.EstimateFailureAction == EstimateFailureAction.AskApproval;
            Assert.Equal(asks ? 1 : 0, asked.Count);
            Assert.All(asked, request => Assert.True(request.EstimatedRows is null && request.EstimateFailed));
            Assert.Equal(!asks, result.IsSuccess);
            Assert.Null(Assert.Single(fx.History.Entries).EstimatedRows);
        }
    }

    [Theory]
    [InlineData("ignores the token")]
    [InlineData("blocks its thread")]
    [InlineData("blocks while cancelling")]
    public async Task A_provider_that_does_not_stop_cannot_hold_the_request_past_the_timeout(string behaviour)
    {
        var fx = Arrange();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        fx.Provider.OnEstimate = (_, token) =>
        {
            if (behaviour == "blocks while cancelling")
            {
                token.Register(() => gate.Wait(TimeSpan.FromMinutes(1)));
            }

            started.TrySetResult();
            if (behaviour == "blocks its thread")
            {
                gate.Wait(TimeSpan.FromMinutes(1));
            }

            return new TaskCompletionSource<long?>().Task;
        };

        try
        {
            var pending = Task.Run(() => Run(fx));
            await started.Task;
            Assert.False(pending.IsCompleted);

            // On the pool: with a blocking callback, advancing the clock could block as well.
            var advance = Task.Run(() => fx.Time.Advance(TimeSpan.FromSeconds(QueryGateway.EstimateTimeoutSeconds)));

            Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
            await advance.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Single(fx.Provider.Requests);
        }
        finally
        {
            gate.Set();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_during_the_estimate_ends_the_request_without_running(bool fromActivity)
    {
        var fx = Arrange();
        using var caller = new CancellationTokenSource();
        fx.Provider.OnEstimate = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        };
        var running = fx.WaitForRunning();

        var pending = Run(fx, token: caller.Token);
        var query = await running;
        if (fromActivity)
        {
            Assert.True(fx.Activity.Cancel(query.Id));
        }
        else
        {
            caller.Cancel();
        }

        var result = await pending;
        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Empty(fx.Provider.Requests);
        Assert.Equal(RequestOutcome.Cancelled, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task Reads_that_already_need_approval_ask_once_and_show_the_estimate()
    {
        var fx = Arrange(Limited with { RequireApprovalForReads = true }, estimate: 7);
        var asked = Answer(fx, approve: true);

        Assert.True((await Run(fx)).IsSuccess);

        Assert.Equal(7, Assert.Single(asked).EstimatedRows);
    }

    [Fact]
    public async Task A_failed_estimate_is_not_the_reason_when_reads_need_approval_anyway()
    {
        var fx = Arrange(LimitedAskOnFailure with { RequireApprovalForReads = true });
        var asked = Answer(fx, approve: true);

        Assert.True((await Run(fx)).IsSuccess);

        Assert.False(Assert.Single(asked).EstimateFailed);
    }

    [Theory]
    [InlineData(ReadSql, Limit, EstimateFailureAction.AskApproval, false)]
    [InlineData(ReadSql, Limit + 1, EstimateFailureAction.Run, true)]
    [InlineData(TwoReadsSql, 600L, EstimateFailureAction.Run, true)]
    [InlineData(ReadSql, null, EstimateFailureAction.Run, false)]
    [InlineData(ReadSql, null, EstimateFailureAction.AskApproval, true)]
    public async Task Execute_sql_with_only_reads_follows_the_same_limit(
        string sql, long? estimate, EstimateFailureAction onFailure, bool asks)
    {
        var fx = Arrange(Limited with { EstimateFailureAction = onFailure }, estimate);
        var asked = Answer(fx, approve: false);

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(asks ? 1 : 0, asked.Count);
        Assert.All(asked, request => Assert.Equal(estimate is null, request.EstimateFailed));
        Assert.Equal(asks ? BlockReason.ApprovalDenied : null, result.Reason);
        Assert.Equal(asks ? 0 : 1, fx.Provider.Requests.Count);
        Assert.Equal(sql == TwoReadsSql ? estimate * 2 : estimate, Assert.Single(fx.History.Entries).EstimatedRows);
    }

    [Fact]
    public async Task A_grant_covers_only_the_requests_it_already_matched()
    {
        var fx = Arrange(estimate: Limit + 1);
        fx.Analyzer.Register("SELECT * FROM PEDIDOS", Analyses.Read("SELECT * FROM PEDIDOS", "PEDIDOS"));
        var client = GatewayFixture.NewClient();
        var asked = Answer(fx, approve: true, TimeSpan.FromMinutes(10));

        await Run(fx, client);
        await Run(fx, client, OtherReadSql);
        Assert.Single(asked);
        await Run(fx, client, "SELECT * FROM PEDIDOS");

        Assert.Equal(2, asked.Count);
        Assert.Equal([false, true, false], fx.History.Entries.Select(entry => entry.ViaGrant));
        Assert.All(fx.History.Entries, entry => Assert.Equal(Limit + 1, entry.EstimatedRows));
    }

    [Fact]
    public async Task The_estimate_uses_the_main_user_and_a_shorter_connection_timeout()
    {
        var fx = Arrange(estimate: 1);
        fx.AddConnection(GatewayFixture.NewProfile("ESTOQUE_HML", rules: Limited with { TimeoutSeconds = 2 }) with
        {
            WriteUsername = "writer",
            EncryptedWritePassword = fx.Vault.Encrypt("w"),
        });

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "ESTOQUE_HML", ReadSql, null, default);

        var call = fx.Provider.Calls[0];
        Assert.Equal(nameof(IDatabaseProvider.EstimateRowsAsync), call.Method);
        Assert.Equal("user", call.Profile.Username);
        Assert.Null(call.Profile.WriteUsername);
        Assert.Equal(2, fx.Provider.EstimateCalls[0].TimeoutSeconds);
    }

    [Fact]
    public async Task Requests_refused_by_a_rule_are_not_estimated()
    {
        var fx = Arrange(Limited with { BlockedTables = ["CLIENTES"] }, estimate: 1);

        Assert.Equal(BlockReason.TableBlocked, (await Run(fx)).Reason);

        Assert.Empty(fx.Provider.EstimateCalls);
    }

    [Fact]
    public async Task Requests_with_any_write_are_not_estimated()
    {
        var fx = Arrange(LimitedAskOnFailure, estimate: Limit + 1);
        const string mixedSql = ReadSql + "; " + UpdateSql;
        fx.Analyzer.Register(mixedSql, Analyses.Of(
            Analyses.Statement(StatementKind.Select, ReadSql, objects: "CLIENTES"),
            Analyses.Statement(StatementKind.Update, UpdateSql, objects: "CLIENTES")));
        SaveQuery(fx, UpdateSql);
        var asked = Answer(fx, approve: false);

        Assert.True((await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", mixedSql, null, default)).IsSuccess);
        Assert.True((await RunSaved(fx)).IsSuccess);

        Assert.Empty(asked);
        Assert.Empty(fx.Provider.EstimateCalls);
    }

    [Fact]
    public async Task A_saved_query_asks_above_the_limit_adding_up_its_statements()
    {
        var fx = Arrange(estimate: 600);
        SaveQuery(fx, TwoReadsSql);
        var asked = Answer(fx, approve: false);

        Assert.Equal(BlockReason.ApprovalDenied, (await RunSaved(fx)).Reason);

        Assert.Equal(1200, Assert.Single(asked).EstimatedRows);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task A_saved_query_with_waived_approval_never_asks()
    {
        var fx = Arrange(estimate: Limit + 1);
        SaveQuery(fx, ReadSql, skipApproval: true);
        var asked = Answer(fx, approve: false);

        Assert.True((await RunSaved(fx)).IsSuccess);

        Assert.Empty(asked);
        Assert.Empty(fx.Provider.EstimateCalls);
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle, ReadSql)]
    [InlineData(
        DatabaseKind.SqlServer,
        "DECLARE @ID bigint, @VALOR decimal(38, 10), @DESDE datetime2, @NOME nvarchar(4000), @VAZIO nvarchar(4000);\n" + ReadSql)]
    [InlineData(DatabaseKind.PostgreSql, null)]
    public async Task Parameters_reach_the_estimate_without_their_values(DatabaseKind kind, string? expected)
    {
        var fx = Arrange(LimitedAskOnFailure, estimate: 1, kind);
        SaveQuery(
            fx,
            ReadSql,
            skipApproval: false,
            new SavedQueryParameter { Name = "ID", Type = SavedQueryParameterType.Number },
            new SavedQueryParameter { Name = "VALOR", Type = SavedQueryParameterType.Number },
            new SavedQueryParameter { Name = "DESDE", Type = SavedQueryParameterType.Date },
            new SavedQueryParameter { Name = "NOME", Type = SavedQueryParameterType.Text },
            new SavedQueryParameter { Name = "VAZIO", Type = SavedQueryParameterType.Number, Required = false });
        var asked = Answer(fx, approve: true);

        var result = await RunSaved(fx, new()
        {
            ["ID"] = 5L, ["VALOR"] = 1.5m, ["DESDE"] = "2026-01-01", ["NOME"] = "x'; DROP TABLE CLIENTES --",
        });

        Assert.True(result.IsSuccess);
        Assert.Equal(expected is null ? [] : [expected], fx.Provider.EstimateCalls.Select(call => call.Text));
        Assert.Equal(expected is null ? 1 : 0, asked.Count);
        Assert.Equal(ReadSql, Assert.Single(fx.Provider.Requests).Statements[0].Text);
    }
}
