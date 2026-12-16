namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>Write preview (phase 3e): statements run first, the user is asked with the affected rows, then commit or rollback.</summary>
public sealed class PreviewTests
{
    private const string UpdateSql = "UPDATE T SET A = 1";
    private const string DdlSql = "CREATE TABLE X (A INT)";
    private const string BlockSql = "BEGIN NULL; END;";
    private const string MixedSql = "UPDATE T SET A = 1; SELECT * FROM T";
    private const string ReadSql = "SELECT * FROM T";
    private const string TwoUpdatesSql = "UPDATE T SET A = 1; UPDATE T SET B = 2";

    private static ExecutionResult Updated(int rows) =>
        new() { Statements = [new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = rows }] };

    /// <summary>A connection with the preview switch on and UPDATE needing approval.</summary>
    private static GatewayFixture Arrange(
        ConnectionRules? rules = null, bool requiresApproval = true, params SqlPermission[] extra)
    {
        var fx = new GatewayFixture();
        var permissions = GatewayFixture.Permissions(
            [(SqlPermission.Update, requiresApproval), .. extra.Select(permission => (permission, true))]);
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: permissions,
            rules: rules ?? new ConnectionRules { PreviewWritesBeforeApproval = true }));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        fx.Provider.Result = Updated(3);
        return fx;
    }

    private static Task<GatewayResult<ExecutionResult>> Execute(GatewayFixture fx, string sql, CancellationToken ct = default) =>
        fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, ct);

    /// <summary>One UPDATE of three rows whose sample shows two of them (ID, NOME, EMAIL, OBS).</summary>
    private static ExecutionResult UpdatedWithSample() => new()
    {
        Statements =
        [
            new StatementResult
            {
                Index = 0,
                Kind = StatementKind.Update,
                AffectedRows = 3,
                Sample = new PreviewSample
                {
                    Columns =
                    [
                        new ColumnInfo("ID", "NUMBER"),
                        new ColumnInfo("NOME", "VARCHAR2"),
                        new ColumnInfo("EMAIL", "VARCHAR2"),
                        new ColumnInfo("OBS", "VARCHAR2"),
                    ],
                    Before =
                    [
                        new object?[] { 1L, "Fulano", "fulano@exemplo.test", "ligar para fulano@exemplo.test" },
                        new object?[] { 2L, "Beltrano", null, "sem contato" },
                    ],
                    After =
                    [
                        new object?[] { 1L, "Fulano", "fulano@exemplo.test", "inativo, fulano@exemplo.test" },
                        new object?[] { 2L, "Beltrano", null, "inativo" },
                    ],
                    Truncated = true,
                },
            },
        ],
    };

    [Fact]
    public async Task Preview_runs_first_asks_with_the_affected_rows_and_commits_on_approval()
    {
        var fx = Arrange();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;

        Assert.Equal(3, request.PreviewAffectedRows);
        Assert.Single(fx.Provider.Requests);
        Assert.Null(fx.Provider.LastConfirmation);
        Assert.True(fx.Approvals.Resolve(request.Id, approved: true));

        var result = await pending;
        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Committed);
        Assert.True(fx.Provider.LastConfirmation);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(3, entry.AffectedRows);
        Assert.Empty(fx.Activity.Running);
    }

    [Fact]
    public async Task Affected_rows_are_summed_across_statements()
    {
        var fx = Arrange();
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 3 },
                new StatementResult { Index = 1, Kind = StatementKind.Update, AffectedRows = 4 },
            ],
        };
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;

        Assert.Equal(7, request.PreviewAffectedRows);
    }

    [Fact]
    public async Task Denied_preview_rolls_back_and_says_nothing_was_changed()
    {
        var fx = Arrange();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        fx.Approvals.Resolve((await requested).Id, approved: false);

        var result = await pending;
        Assert.Equal(RequestOutcome.Denied, result.Outcome);
        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
        Assert.Contains("Nothing was changed", result.Message);
        Assert.False(fx.Provider.LastConfirmation);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOutcome.Denied, entry.Outcome);
        Assert.Equal(BlockReason.ApprovalDenied, entry.Reason);
    }

    [Fact]
    public async Task Expired_preview_rolls_back()
    {
        var fx = Arrange();
        fx.Settings.Current = new AppSettings { ApprovalTimeoutSeconds = 120 };
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        await requested;
        fx.Time.Advance(TimeSpan.FromSeconds(121));

        var result = await pending;
        Assert.Equal(RequestOutcome.Denied, result.Outcome);
        Assert.Equal(BlockReason.ApprovalExpired, result.Reason);
        Assert.Contains("Nothing was changed", result.Message);
        Assert.False(fx.Provider.LastConfirmation);
        Assert.Equal(BlockReason.ApprovalExpired, Assert.Single(fx.History.Entries).Reason);
        Assert.Empty(fx.Approvals.Pending);
    }

    [Fact]
    public async Task Affected_rows_limit_exceeded_never_asks_for_approval()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true, MaxAffectedRows = 2 });
        fx.Provider.OnExecute = (_, _) => throw new AffectedRowsLimitExceededException(2, 3);
        var asked = false;
        fx.Approvals.Requested += (_, _) => asked = true;

        var result = await Execute(fx, UpdateSql);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.AffectedRowsLimitExceeded, result.Reason);
        Assert.False(asked);
        Assert.Null(fx.Provider.LastConfirmation);
        Assert.Equal(BlockReason.AffectedRowsLimitExceeded, Assert.Single(fx.History.Entries).Reason);
    }

    [Fact]
    public async Task Approval_after_the_statement_timeout_still_commits()
    {
        // TimeoutSeconds 10 + 5 s grace = 15 s for the statements; the approval only expires after 120 s.
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true, TimeoutSeconds = 10 });
        fx.Settings.Current = new AppSettings { ApprovalTimeoutSeconds = 120 };
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;

        // The user takes a minute: four times the statement window.
        fx.Time.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(50);

        Assert.False(pending.IsCompleted);
        Assert.False(fx.Provider.LastToken.IsCancellationRequested);
        Assert.Single(fx.Activity.Running);

        Assert.True(fx.Approvals.Resolve(request.Id, approved: true));
        var result = await pending;

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Committed);
        Assert.True(fx.Provider.LastConfirmation);
        Assert.Equal(RequestOutcome.Executed, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task Denial_after_the_statement_timeout_is_a_denial_not_a_timeout()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true, TimeoutSeconds = 10 });
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;
        fx.Time.Advance(TimeSpan.FromSeconds(60));
        fx.Approvals.Resolve(request.Id, approved: false);

        var result = await pending;
        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
    }

    [Fact]
    public async Task Statements_that_overrun_their_window_time_out_without_asking()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true, TimeoutSeconds = 10 });
        // The statements "take" 20 s: the 15 s window elapses before confirm is reached.
        fx.Provider.OnExecute = (_, _) =>
        {
            fx.Time.Advance(TimeSpan.FromSeconds(20));
            return Task.FromResult(Updated(3));
        };
        var asked = false;
        fx.Approvals.Requested += (_, _) => asked = true;

        var result = await Execute(fx, UpdateSql);

        Assert.Equal(RequestOutcome.Failed, result.Outcome);
        Assert.Equal(BlockReason.Timeout, result.Reason);
        Assert.False(asked);
        Assert.Null(fx.Provider.LastConfirmation);
    }

    [Fact]
    public async Task Caller_cancellation_while_waiting_cancels_and_rolls_back()
    {
        var fx = Arrange();
        using var cts = new CancellationTokenSource();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql, cts.Token);
        await requested;
        cts.Cancel();

        var result = await pending;
        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Contains("Nothing was changed", result.Message);
        Assert.Null(fx.Provider.LastConfirmation);
        Assert.Empty(fx.Approvals.Pending);
        Assert.Equal(RequestOutcome.Cancelled, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task The_query_is_marked_as_awaiting_approval_during_the_wait_and_running_again_after()
    {
        var fx = Arrange();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var states = new List<RunningQueryState>();
        fx.Activity.Changed += (_, _) =>
        {
            foreach (var query in fx.Activity.Running)
            {
                if (states.Count == 0 || states[^1] != query.State)
                {
                    states.Add(query.State);
                }
            }
        };

        var pending = Execute(fx, UpdateSql);
        var request = await requested;

        // One entry in the monitor, and it is the one waiting: "Em uso" shows the approval only.
        Assert.Equal(RunningQueryState.AwaitingApproval, Assert.Single(fx.Activity.Running).State);
        Assert.Single(fx.Approvals.Pending);

        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;

        Assert.Equal([RunningQueryState.Running, RunningQueryState.AwaitingApproval, RunningQueryState.Running], states);
        Assert.Empty(fx.Activity.Running);
    }

    [Fact]
    public async Task Cancel_from_the_activity_screen_while_waiting_cancels_and_rolls_back()
    {
        var fx = Arrange();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        await requested;
        var running = Assert.Single(fx.Activity.Running);
        Assert.True(fx.Activity.Cancel(running.Id));

        var result = await pending;
        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Null(fx.Provider.LastConfirmation);
        Assert.Empty(fx.Approvals.Pending);
    }

    [Fact]
    public async Task Provider_failure_after_the_preview_is_reported_and_never_commits()
    {
        var fx = Arrange();
        fx.Provider.OnExecute = (_, _) => throw new InvalidOperationException("unexpected");
        var result = await Execute(fx, UpdateSql);

        Assert.False(result.IsSuccess);
        Assert.Null(fx.Provider.LastConfirmation);
    }

    [Fact]
    public async Task Preview_off_keeps_approval_before_running()
    {
        var fx = Arrange(new ConnectionRules());
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;

        Assert.Null(request.PreviewAffectedRows);
        Assert.Empty(fx.Provider.Requests);
        fx.Approvals.Resolve(request.Id, approved: true);
        Assert.True((await pending).IsSuccess);
        Assert.Null(fx.Provider.LastConfirmation);
    }

    [Fact]
    public async Task Preview_on_without_the_need_for_approval_runs_the_normal_path()
    {
        var fx = Arrange(requiresApproval: false);
        var asked = false;
        fx.Approvals.Requested += (_, _) => asked = true;

        var result = await Execute(fx, UpdateSql);

        Assert.True(result.IsSuccess);
        Assert.False(asked);
        Assert.Null(fx.Provider.LastConfirmation);
    }

    [Theory]
    [InlineData("ddl")]
    [InlineData("block")]
    [InlineData("mixed")]
    [InlineData("read")]
    public async Task Other_statements_keep_approval_before_running(string scenario)
    {
        var fx = Arrange(
            new ConnectionRules { PreviewWritesBeforeApproval = true, RequireApprovalForReads = scenario == "read" },
            true,
            SqlPermission.Ddl,
            SqlPermission.ProceduralCode,
            SqlPermission.MultipleStatements);
        var sql = scenario switch
        {
            "ddl" => DdlSql,
            "block" => BlockSql,
            "mixed" => MixedSql,
            _ => ReadSql,
        };
        fx.Analyzer.Register(DdlSql, Analyses.Of(Analyses.Statement(StatementKind.Ddl, DdlSql)));
        fx.Analyzer.Register(BlockSql, Analyses.Of(Analyses.Statement(StatementKind.ProceduralBlock, BlockSql)));
        fx.Analyzer.Register(MixedSql, Analyses.Of(
            Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T"),
            Analyses.Statement(StatementKind.Select, ReadSql, objects: "T")));
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, sql);
        var request = await requested;

        Assert.Null(request.PreviewAffectedRows);
        Assert.Empty(fx.Provider.Requests);
        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;
        Assert.Single(fx.Provider.Requests);
        Assert.Null(fx.Provider.LastConfirmation);
    }

    [Fact]
    public async Task Preview_of_one_statement_asks_the_provider_for_a_sample()
    {
        var fx = Arrange();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        fx.Approvals.Resolve((await requested).Id, approved: true);
        await pending;

        Assert.Equal(QueryGateway.PreviewSampleRows, Assert.Single(fx.Provider.Requests).SampleRows);
    }

    [Fact]
    public async Task Preview_of_several_statements_asks_for_the_count_only()
    {
        var fx = Arrange(extra: SqlPermission.MultipleStatements);
        fx.Analyzer.Register(TwoUpdatesSql, Analyses.Of(
            Analyses.Statement(StatementKind.Update, "UPDATE T SET A = 1", objects: "T"),
            Analyses.Statement(StatementKind.Update, "UPDATE T SET B = 2", objects: "T")));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, TwoUpdatesSql);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;

        Assert.Equal(0, Assert.Single(fx.Provider.Requests).SampleRows);
        Assert.Null(request.Sample);
    }

    [Fact]
    public async Task Writes_outside_the_preview_ask_for_no_sample()
    {
        var off = Arrange(new ConnectionRules());
        var requested = GatewayFixture.WaitForRequest(off.Approvals);
        var pending = Execute(off, UpdateSql);
        off.Approvals.Resolve((await requested).Id, approved: true);
        await pending;

        var withoutApproval = Arrange(requiresApproval: false);
        await Execute(withoutApproval, UpdateSql);

        Assert.Equal(0, Assert.Single(off.Provider.Requests).SampleRows);
        Assert.Equal(0, Assert.Single(withoutApproval.Provider.Requests).SampleRows);
    }

    [Fact]
    public async Task The_approval_shows_the_sample_masked_by_column_name_and_by_content()
    {
        var fx = Arrange(new ConnectionRules
        {
            PreviewWritesBeforeApproval = true,
            MaskedColumnPatterns = ["NOME", "*EMAIL*"],
            MaskedValueKinds = SensitiveValueKind.Email,
        });
        fx.Provider.Result = UpdatedWithSample();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;

        var sample = Assert.IsType<PreviewSample>(request.Sample);
        Assert.Equal(["ID", "NOME", "EMAIL", "OBS"], sample.Columns.Select(column => column.Name));
        Assert.True(sample.Truncated);
        Assert.Equal(3, request.PreviewAffectedRows);
        foreach (var row in sample.Before.Concat(sample.After))
        {
            Assert.Equal("***", row[1]);
            Assert.DoesNotContain("exemplo", (string)row[3]!, StringComparison.Ordinal);
        }

        Assert.Equal("***", sample.Before[0][2]);
        Assert.Null(sample.Before[1][2]);
        Assert.Equal(1L, sample.Before[0][0]);
        Assert.Equal("sem contato", sample.Before[1][3]);
        Assert.Equal("inativo", sample.After[1][3]);
    }

    [Fact]
    public async Task A_sample_without_rows_is_left_out_of_the_approval()
    {
        var fx = Arrange();
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Update,
                    AffectedRows = 0,
                    Sample = new PreviewSample { Columns = [new ColumnInfo("ID", "NUMBER")], Before = [], After = [] },
                },
            ],
        };
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: true);
        await pending;

        Assert.Equal(0, request.PreviewAffectedRows);
        Assert.Null(request.Sample);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_sample_never_reaches_the_ai_nor_the_history(bool approve)
    {
        var fx = Arrange();
        fx.Provider.Result = UpdatedWithSample();
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = Execute(fx, UpdateSql);
        var request = await requested;
        fx.Approvals.Resolve(request.Id, approved: approve);
        var result = await pending;

        Assert.NotNull(request.Sample);
        Assert.All(result.Value?.Statements ?? [], statement => Assert.Null(statement.Sample));
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(approve ? 3 : null, entry.AffectedRows);
        Assert.DoesNotContain(
            "Fulano",
            string.Join("|", entry.Operations, entry.ReasonDetail, result.Message),
            StringComparison.Ordinal);
    }
}
