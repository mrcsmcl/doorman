namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>
/// Grants through the gateway: one approval with "liberar parecidas" lets similar requests of run_query, execute_sql
/// (also with the write preview) and run_saved_query skip the question, and nothing else.
/// </summary>
public sealed class GrantTests
{
    private const string UpdateSql = "UPDATE CLIENTES SET ATIVO = 0 WHERE ID = 1";
    private const string OtherUpdateSql = "UPDATE CLIENTES SET ATIVO = 1 WHERE ID = 2";
    private const string DeleteSql = "DELETE FROM CLIENTES WHERE ID = 1";
    private const string OrdersSql = "UPDATE PEDIDOS SET ATIVO = 0";
    private const string ReadSql = "SELECT * FROM CLIENTES";
    private const string OtherReadSql = "SELECT NOME FROM CLIENTES WHERE ID = 3";
    private const string OrdersReadSql = "SELECT * FROM PEDIDOS";
    private const string SavedSql = "UPDATE CLIENTES SET ATIVO = 0 WHERE ID = :CLIENTE_ID";

    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    /// <summary>VENDAS_DEV with UPDATE and DELETE asking for approval, and the SQL used by these tests registered.</summary>
    private static GatewayFixture Arrange(ConnectionRules? rules = null)
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions((SqlPermission.Update, true), (SqlPermission.Delete, true)),
            rules: rules));
        Register(fx, UpdateSql, StatementKind.Update, "CLIENTES");
        Register(fx, OtherUpdateSql, StatementKind.Update, "clientes");
        Register(fx, DeleteSql, StatementKind.Delete, "CLIENTES");
        Register(fx, OrdersSql, StatementKind.Update, "PEDIDOS");
        Register(fx, ReadSql, StatementKind.Select, "CLIENTES");
        Register(fx, OtherReadSql, StatementKind.Select, "CLIENTES");
        Register(fx, OrdersReadSql, StatementKind.Select, "PEDIDOS");
        Register(fx, SavedSql, StatementKind.Update, "CLIENTES");
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 1 }],
        };
        return fx;
    }

    private static void Register(GatewayFixture fx, string sql, StatementKind kind, string table) =>
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(kind, sql, objects: table)));

    /// <summary>Runs <paramref name="call"/>, answers its approval with "Aprovar e liberar parecidas" and returns the result.</summary>
    private static async Task<T> ApproveWithGrant<T>(GatewayFixture fx, Func<Task<T>> call)
    {
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var pending = call();
        var request = await requested;
        Assert.True(fx.Approvals.Resolve(request.Id, approved: true, TenMinutes));
        return await pending;
    }

    /// <summary>Denies any request that reaches the person, so a test expecting no question fails instead of hanging.</summary>
    private static List<ApprovalRequest> DenyEveryQuestion(GatewayFixture fx)
    {
        var asked = new List<ApprovalRequest>();
        fx.Approvals.Requested += (_, request) =>
        {
            asked.Add(request);
            fx.Approvals.Resolve(request.Id, approved: false);
        };
        return asked;
    }

    private static Task<GatewayResult<ExecutionResult>> Execute(GatewayFixture fx, ClientContext client, string sql) =>
        fx.Gateway.ExecuteSqlAsync(client, "VENDAS_DEV", sql, null, default);

    [Fact]
    public async Task Execute_sql_runs_similar_requests_without_asking_and_history_marks_them()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();

        var first = await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);
        var second = await Execute(fx, client, OtherUpdateSql);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Empty(asked);
        Assert.Equal(2, fx.Provider.Requests.Count);
        Assert.Equal([false, true], fx.History.Entries.Select(entry => entry.ViaGrant));
        Assert.All(fx.History.Entries, entry => Assert.Equal(RequestOutcome.Executed, entry.Outcome));
    }

    [Fact]
    public async Task Another_operation_object_or_client_still_asks()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);

        var delete = await Execute(fx, client, DeleteSql);
        var orders = await Execute(fx, client, OrdersSql);
        var otherClient = await Execute(fx, GatewayFixture.NewClient("Cursor"), UpdateSql);

        Assert.Equal(3, asked.Count);
        Assert.All([delete, orders, otherClient], result => Assert.Equal(BlockReason.ApprovalDenied, result.Reason));
        Assert.DoesNotContain(fx.History.Entries.Skip(1), entry => entry.ViaGrant);
    }

    [Fact]
    public async Task After_the_grant_expires_the_request_asks_again()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);

        fx.Time.Advance(TenMinutes);
        var result = await Execute(fx, client, OtherUpdateSql);

        Assert.Single(asked);
        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
    }

    [Fact]
    public async Task A_revoked_grant_no_longer_applies()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);

        Assert.True(fx.Approvals.Revoke(Assert.Single(fx.Approvals.Grants).Id));
        await Execute(fx, client, OtherUpdateSql);

        Assert.Single(asked);
    }

    [Fact]
    public async Task Locking_and_pausing_drop_the_grants_before_the_next_request()
    {
        var fx = Arrange();
        var events = new FakeEventLog();
        using var keeper = new GrantKeeper(fx.Approvals, fx.Vault, fx.Control, events);
        keeper.Start();
        var client = GatewayFixture.NewClient();

        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        fx.Vault.Lock();
        var whileLocked = await Execute(fx, client, OtherUpdateSql);
        fx.Vault.State = VaultState.Unlocked;

        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        fx.Control.Pause();
        var whilePaused = await Execute(fx, client, OtherUpdateSql);
        fx.Control.Resume();

        var asked = DenyEveryQuestion(fx);
        var afterwards = await Execute(fx, client, OtherUpdateSql);

        Assert.Equal(BlockReason.VaultLocked, whileLocked.Reason);
        Assert.Equal(BlockReason.Paused, whilePaused.Reason);
        Assert.Single(asked);
        Assert.Equal(BlockReason.ApprovalDenied, afterwards.Reason);
    }

    [Fact]
    public async Task Run_query_reads_are_covered_when_reads_need_approval()
    {
        var fx = Arrange(new ConnectionRules { RequireApprovalForReads = true });
        var client = GatewayFixture.NewClient();
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Select, Result = new QueryResult() }],
        };

        await ApproveWithGrant(fx, () => fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", ReadSql, null, default));
        var asked = DenyEveryQuestion(fx);
        var similar = await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", OtherReadSql, null, default);
        var other = await fx.Gateway.RunQueryAsync(client, "VENDAS_DEV", OrdersReadSql, null, default);

        Assert.True(similar.IsSuccess);
        Assert.Equal(BlockReason.ApprovalDenied, other.Reason);
        Assert.Single(asked);
        Assert.Equal([false, true, false], fx.History.Entries.Select(entry => entry.ViaGrant));
    }

    [Fact]
    public async Task Write_preview_commits_at_once_under_a_grant()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true });
        var client = GatewayFixture.NewClient();
        var first = await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);
        var states = new List<RunningQueryState>();
        fx.Activity.Changed += (_, _) => states.AddRange(fx.Activity.Running.Select(query => query.State));

        var second = await Execute(fx, client, OtherUpdateSql);

        Assert.True(first.Value!.Committed);
        Assert.True(second.IsSuccess);
        Assert.True(second.Value!.Committed);
        Assert.True(fx.Provider.LastConfirmation);
        Assert.Empty(asked);
        Assert.DoesNotContain(RunningQueryState.AwaitingApproval, states);
        Assert.True(fx.History.Entries[^1].ViaGrant);
        Assert.Equal(1, fx.History.Entries[^1].AffectedRows);
    }

    [Fact]
    public async Task Write_preview_with_a_sample_still_commits_at_once_under_a_grant()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true });
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Update,
                    AffectedRows = 1,
                    Sample = new PreviewSample
                    {
                        Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("ATIVO", "NUMBER")],
                        Before = [new object?[] { 2L, 0L }],
                        After = [new object?[] { 2L, 1L }],
                    },
                },
            ],
        };

        var result = await Execute(fx, client, OtherUpdateSql);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Committed);
        Assert.Null(Assert.Single(result.Value.Statements).Sample);
        Assert.Equal(QueryGateway.PreviewSampleRows, fx.Provider.Requests[^1].SampleRows);
        Assert.True(fx.Provider.LastConfirmation);
        Assert.Empty(asked);
        Assert.True(fx.History.Entries[^1].ViaGrant);
        Assert.Equal(1, fx.History.Entries[^1].AffectedRows);
    }

    [Fact]
    public async Task The_affected_rows_limit_still_applies_under_a_grant()
    {
        var fx = Arrange(new ConnectionRules { PreviewWritesBeforeApproval = true, MaxAffectedRows = 2 });
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);
        fx.Provider.OnExecute = (_, _) => throw new AffectedRowsLimitExceededException(2, 3);

        var result = await Execute(fx, client, OtherUpdateSql);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.AffectedRowsLimitExceeded, result.Reason);
        Assert.Empty(asked);
        Assert.Equal(2, fx.Provider.Requests[^1].MaxAffectedRows);
    }

    [Fact]
    public async Task Run_saved_query_goes_through_the_same_grant()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();
        var profile = fx.Connections.GetByName("VENDAS_DEV")!;
        fx.SavedQueries.Save(new SavedQuery
        {
            Name = "DESATIVAR_CLIENTE",
            ConnectionId = profile.Id,
            Sql = SavedSql,
            Parameters = [new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Number }],
        });
        var args = new Dictionary<string, object?> { ["CLIENTE_ID"] = 7 };

        await ApproveWithGrant(fx, () => fx.Gateway.RunSavedQueryAsync(client, "DESATIVAR_CLIENTE", args, default));
        var asked = DenyEveryQuestion(fx);
        var again = await fx.Gateway.RunSavedQueryAsync(client, "DESATIVAR_CLIENTE", args, default);
        var adHoc = await Execute(fx, client, UpdateSql);

        Assert.True(again.IsSuccess);
        Assert.True(adHoc.IsSuccess);
        Assert.Empty(asked);
        Assert.Equal([false, true, true], fx.History.Entries.Select(entry => entry.ViaGrant));
    }

    [Fact]
    public async Task Rules_checked_before_approval_still_block_under_a_grant()
    {
        var fx = Arrange();
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(fx, () => Execute(fx, client, UpdateSql));
        var asked = DenyEveryQuestion(fx);
        var profile = fx.Connections.GetByName("VENDAS_DEV")!;
        fx.Connections.Add(profile with { Rules = profile.Rules with { BlockedTables = ["CLIENTES"] } });

        var result = await Execute(fx, client, UpdateSql);

        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(asked);
    }
}
