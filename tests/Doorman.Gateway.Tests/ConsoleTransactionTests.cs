namespace Doorman.Gateway.Tests;

using System.Globalization;
using System.Text;
using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>
/// Manual transactions of the Console (phase 4.3): what opens one, which user runs what, what a failure undoes, every way of
/// leaving it (with and without an answer), the warning, the grid and the history.
/// </summary>
public sealed class ConsoleTransactionTests
{
    private const string ReadSql = "SELECT * FROM CLIENTES";
    private const string UpdateSql = "UPDATE CLIENTES SET ATIVO = 1";
    private const string DeleteSql = "DELETE FROM CLIENTES";
    private const string DdlSql = "CREATE TABLE NOVA (ID NUMBER)";
    private const string MixedSql = UpdateSql + ";" + DdlSql;
    private const string CommitSql = "COMMIT";
    private const string MainUser = "user";
    private const string WriteUser = "CONSOLE_ESCRITA";
    private const string WritePassword = "senha-escrita";

    private static readonly TimeSpan RealLimit = TimeSpan.FromSeconds(20);

    private sealed class Fixture
    {
        public Fixture()
        {
            Provider = new FakeTransactionalProvider(Plain);
            Service = new ConsoleService(
                Vault,
                Connections,
                Analyzer,
                new FakeProviderFactory(Provider),
                History,
                Settings,
                Confirmer,
                new ConsoleServiceOptions("Console (teste)"),
                Time,
                NullLogger<ConsoleService>.Instance,
                Prompt);
            Service.TransactionEnded += (_, end) => Ends.Add(end);
            Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "CLIENTES"));
            Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql)));
            Analyzer.Register(DeleteSql, Analyses.Of(Analyses.Statement(StatementKind.Delete, DeleteSql)));
            Analyzer.Register(DdlSql, Analyses.Of(Analyses.Statement(StatementKind.Ddl, DdlSql)));
            Analyzer.Register(
                MixedSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql), Analyses.Statement(StatementKind.Ddl, DdlSql)));
            Analyzer.Register(CommitSql, Analyses.Of(Analyses.Statement(StatementKind.TransactionControl, CommitSql)));
        }

        public FakeTimeProvider Time { get; } = new(GatewayFixture.Start);

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public FakeAnalyzer Analyzer { get; } = new();

        public FakeProvider Plain { get; } = new();

        public FakeTransactionalProvider Provider { get; }

        public FakeHistory History { get; } = new();

        public FakeSettings Settings { get; } = new();

        public FakeConfirmer Confirmer { get; } = new();

        public FakeTransactionPrompt Prompt { get; } = new();

        public ConsoleService Service { get; }

        public List<ConsoleTransactionEnd> Ends { get; } = [];

        /// <summary>The only transaction opened so far.</summary>
        public FakeTransaction Transaction => Assert.Single(Provider.Opened);

        public IEnumerable<string> Tools => History.Entries.Select(entry => entry.Tool);

        public ConnectionProfile Add(
            string name = "VENDAS_DEV", EnvironmentKind environment = EnvironmentKind.Development, string? writeUser = WriteUser)
        {
            var profile = GatewayFixture.NewProfile(environment: environment, encryptedPassword: Vault.Encrypt("senha-leitura")) with
            {
                Id = Guid.NewGuid(),
                Name = name,
                WriteUsername = writeUser,
                EncryptedWritePassword = writeUser is null ? null : Vault.Encrypt(WritePassword),
            };
            Connections.Add(profile);
            return profile;
        }

        public Task<ConsoleResult> Run(ConnectionProfile profile, string sql, bool manual = true, CancellationToken token = default) =>
            Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = sql, Manual = manual }, token);

        public async Task<ConnectionProfile> OpenAsync(ConsoleTransactionAnswer? answer = ConsoleTransactionAnswer.Commit)
        {
            var profile = Add();
            var result = await Run(profile, UpdateSql);
            Assert.True(result.IsSuccess, result.Detail);
            Prompt.Answer = answer;
            return profile;
        }
    }

    private sealed class FakeConfirmer : IConsoleWriteConfirmer
    {
        public Func<bool> Answer { get; set; } = () => true;

        public int Asked { get; private set; }

        public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(Answer());
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var limit = DateTime.UtcNow + RealLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "Timed out.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Reads_before_a_write_open_nothing_and_run_as_the_main_user()
    {
        var fx = new Fixture();
        var profile = fx.Add();

        var result = await fx.Run(profile, ReadSql);

        Assert.True(result.IsSuccess);
        Assert.False(result.InTransaction);
        Assert.Empty(fx.Provider.Opened);
        Assert.Equal(MainUser, Assert.Single(fx.Plain.Calls).Profile.Username);
        Assert.True(Assert.Single(fx.Plain.Requests).ReadOnly);
        Assert.Null(fx.Service.Transaction);
    }

    [Fact]
    public async Task The_automatic_mode_never_opens_one()
    {
        var fx = new Fixture();
        var profile = fx.Add();

        await fx.Run(profile, UpdateSql, manual: false);

        Assert.Empty(fx.Provider.Opened);
        Assert.False(Assert.Single(fx.Plain.Requests).ReadOnly);
    }

    [Fact]
    public async Task The_first_write_opens_it_as_the_write_user_and_everything_after_runs_inside_until_the_commit()
    {
        var fx = new Fixture();
        var profile = fx.Add();

        var write = await fx.Run(profile, UpdateSql);
        var info = fx.Service.Transaction;
        var read = await fx.Run(profile, ReadSql);
        var other = await fx.Run(profile, DeleteSql, manual: false);

        Assert.Equal(ConsoleTransactionNote.Opened, write.Transaction);
        Assert.True(write.InTransaction);
        Assert.False(write.Execution!.Committed);
        Assert.Equal((profile.Id, true, false), (info!.ConnectionId, info.UsesWriteUser, info.IsLong));
        Assert.True(read.InTransaction);
        Assert.False(read.IsWrite);
        Assert.True(other.InTransaction);
        Assert.Equal((WriteUser, WritePassword), (fx.Transaction.Profile.Username, fx.Transaction.Password));
        Assert.Equal([UpdateSql, ReadSql, DeleteSql], fx.Transaction.Pending);
        Assert.Empty(fx.Plain.Calls);

        await fx.Service.CommitAsync();

        Assert.True(fx.Transaction.Committed);
        Assert.Null(fx.Service.Transaction);
        Assert.Equal(ConsoleTransactionOutcome.Committed, Assert.Single(fx.Ends).Outcome);
        Assert.Equal(["console", "console", "console", "console_commit"], fx.Tools);
        var entry = fx.History.Entries[^1];
        Assert.Equal((RequestOrigin.Console, RequestOutcome.Executed, profile.Id), (entry.Origin, entry.Outcome, entry.ConnectionId!.Value));
        Assert.Null(entry.EncryptedSql);

        // Back to the main user.
        await fx.Run(profile, ReadSql);
        Assert.Equal(MainUser, Assert.Single(fx.Plain.Calls).Profile.Username);
    }

    [Fact]
    public async Task Rollback_ends_it_and_is_recorded()
    {
        var fx = new Fixture();
        await fx.OpenAsync();

        await fx.Service.RollbackAsync();

        Assert.True(fx.Transaction.RolledBack);
        Assert.Null(fx.Service.Transaction);
        Assert.Equal(["console", "console_rollback"], fx.Tools);
        Assert.Equal((ConsoleTransactionOutcome.RolledBack, ConsoleTransactionCause.Owner), (fx.Ends[0].Outcome, fx.Ends[0].Cause));

        // Nothing open: nothing happens, nothing is recorded.
        await fx.Service.RollbackAsync();
        await fx.Service.CommitAsync();
        Assert.Equal(2, fx.History.Entries.Count);
    }

    [Fact]
    public async Task Without_a_write_user_it_runs_as_the_main_user()
    {
        var fx = new Fixture();
        await fx.Run(fx.Add(writeUser: null), UpdateSql);

        Assert.Equal(MainUser, fx.Transaction.Profile.Username);
        Assert.False(fx.Service.Transaction!.UsesWriteUser);
    }

    [Fact]
    public async Task In_production_each_write_is_confirmed_and_the_commit_is_not()
    {
        var fx = new Fixture();
        var profile = fx.Add(environment: EnvironmentKind.Production);

        await fx.Run(profile, UpdateSql);
        await fx.Run(profile, ReadSql);
        fx.Confirmer.Answer = () => false;
        var denied = await fx.Run(profile, DeleteSql);
        await fx.Service.CommitAsync();

        Assert.Equal(2, fx.Confirmer.Asked);
        Assert.Equal(BlockReason.ApprovalDenied, denied.Reason);
        Assert.Equal([UpdateSql, ReadSql], fx.Transaction.Pending);
        Assert.True(fx.Transaction.Committed);
        Assert.Empty(fx.Prompt.Asked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_typed_commit_is_refused(bool manual)
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();

        var result = await fx.Run(profile, CommitSql, manual);

        Assert.Equal(BlockReason.StatementNotAllowed, result.Reason);
        Assert.Equal(nameof(StatementKind.TransactionControl), result.Detail);
        Assert.NotNull(fx.Service.Transaction);
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
    }

    [Fact]
    public async Task An_error_keeps_what_was_pending()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        fx.Provider.OnRun = (_, _, _) => throw new FakeDbException("ORA-00942");

        var failed = await fx.Run(profile, DeleteSql);

        Assert.Equal((BlockReason.DatabaseError, "ORA-00942"), (failed.Reason, failed.Detail));
        Assert.True(failed.InTransaction);
        Assert.Equal(ConsoleTransactionNote.None, failed.Transaction);
        Assert.NotNull(fx.Service.Transaction);
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
        await fx.Service.CommitAsync();
        Assert.True(fx.Transaction.Committed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_first_write_that_fails_leaves_nothing_open(bool databaseError)
    {
        var fx = new Fixture();
        fx.Provider.OnRun = (_, _, _) => throw (databaseError ? new FakeDbException("x") : new ArgumentException("x"));

        var failed = await fx.Run(fx.Add(), UpdateSql);

        Assert.Equal(BlockReason.DatabaseError, failed.Reason);
        Assert.False(failed.InTransaction);
        Assert.Null(fx.Service.Transaction);
        Assert.True(fx.Transaction.RolledBack);
        Assert.Empty(fx.Ends);
        Assert.Equal(["console"], fx.Tools);
    }

    [Fact]
    public async Task A_cancel_undoes_the_run_and_keeps_the_transaction()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        fx.Provider.OnRun = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new ExecutionResult();
        };
        using var cts = new CancellationTokenSource();

        var running = fx.Run(profile, DeleteSql, token: cts.Token);
        cts.Cancel();
        var result = await running.WaitAsync(RealLimit);

        Assert.Equal((RequestOutcome.Cancelled, BlockReason.CancelledByUser), (result.Outcome, result.Reason));
        Assert.True(result.InTransaction);
        Assert.NotNull(fx.Service.Transaction);
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_transaction_lost_with_the_connection_is_shown_as_gone(bool driverError)
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        fx.Provider.OnRun = (transaction, _, _) =>
        {
            transaction.Lose();
            throw (driverError ? new FakeDbException("connection lost") : new DatabaseTransactionEndedException());
        };

        var result = await fx.Run(profile, DeleteSql);

        Assert.Equal((BlockReason.DatabaseError, ConsoleTransactionNote.Ended), (result.Reason, result.Transaction));
        Assert.Null(fx.Service.Transaction);
        Assert.False(fx.Transaction.Committed);
        Assert.Equal((ConsoleTransactionOutcome.Unknown, ConsoleTransactionCause.Database), (fx.Ends[0].Outcome, fx.Ends[0].Cause));
        Assert.Equal(RequestOutcome.Failed, fx.History.Entries.Single(entry => entry.Tool == ConsoleService.RollbackTool).Outcome);

        // The next write starts over.
        fx.Provider.OnRun = null;
        Assert.Equal(ConsoleTransactionNote.Opened, (await fx.Run(profile, UpdateSql)).Transaction);
    }

    [Fact]
    public async Task Code_that_ends_or_restarts_the_transaction_is_reported()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        fx.Transaction.WasRestarted = true;
        Assert.Equal(ConsoleTransactionNote.Restarted, (await fx.Run(profile, DeleteSql)).Transaction);

        fx.Provider.OnRun = (transaction, _, _) =>
        {
            transaction.Lose();
            return Task.FromResult(new ExecutionResult());
        };
        var ended = await fx.Run(profile, DeleteSql);

        Assert.True(ended.IsSuccess);
        Assert.Equal(ConsoleTransactionNote.Ended, ended.Transaction);
        Assert.Null(fx.Service.Transaction);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_first_run_that_ended_its_own_transaction_is_not_reported_as_undone(bool fails, bool cancelled)
    {
        // A MySQL procedure that commits, then fails, succeeds or is cancelled.
        var fx = new Fixture();
        using var cts = new CancellationTokenSource();
        fx.Provider.OnRun = (transaction, _, token) =>
        {
            transaction.Lose();
            if (cancelled)
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return fails ? throw new FakeDbException("x") : Task.FromResult(new ExecutionResult());
        };

        var result = await fx.Run(fx.Add(), UpdateSql, token: cts.Token);

        Assert.Equal(!fails, result.IsSuccess);
        Assert.Equal(ConsoleTransactionNote.Ended, result.Transaction);
        Assert.True(result.InTransaction);
        Assert.Null(fx.Service.Transaction);
        var end = Assert.Single(fx.Ends);
        Assert.Equal((ConsoleTransactionOutcome.Unknown, ConsoleTransactionCause.Database), (end.Outcome, end.Cause));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_commit_says_whether_the_outcome_is_known(bool refused)
    {
        var fx = new Fixture();
        await fx.OpenAsync();
        var error = new FakeDbException("ORA-02091");
        fx.Transaction.CommitError = refused ? error : new CommitOutcomeUnknownException(error);

        await fx.Service.CommitAsync();

        var end = Assert.Single(fx.Ends);
        Assert.Equal(refused ? ConsoleTransactionOutcome.CommitRefused : ConsoleTransactionOutcome.Unknown, end.Outcome);
        Assert.Equal(refused ? "ORA-02091" : null, end.Detail);
        Assert.Null(fx.Service.Transaction);
        Assert.Equal((ConsoleService.CommitTool, RequestOutcome.Failed), (fx.History.Entries[^1].Tool, fx.History.Entries[^1].Outcome));
    }

    [Fact]
    public async Task Ddl_that_commits_asks_first_then_commits_explicitly_and_runs_on_its_own()
    {
        var fx = new Fixture();
        fx.Provider.DdlCommits = true;
        var profile = await fx.OpenAsync();

        fx.Prompt.DdlAnswer = false;
        var denied = await fx.Run(profile, DdlSql);
        Assert.Equal(BlockReason.ApprovalDenied, denied.Reason);
        Assert.NotNull(fx.Service.Transaction);

        var mixed = await fx.Run(profile, MixedSql);
        Assert.Equal(BlockReason.DdlMustBeAlone, mixed.Reason);
        Assert.Equal(1, fx.Prompt.DdlAsked);

        fx.Prompt.DdlAnswer = true;
        var ran = await fx.Run(profile, DdlSql);

        Assert.True(ran.IsSuccess);
        Assert.False(ran.InTransaction);
        Assert.True(fx.Transaction.Committed);
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
        Assert.Equal((ConsoleTransactionOutcome.Committed, ConsoleTransactionCause.Ddl), (fx.Ends[0].Outcome, fx.Ends[0].Cause));
        Assert.Equal(WriteUser, Assert.Single(fx.Plain.Calls).Profile.Username);

        // Nothing open: nothing to ask.
        await fx.Run(profile, DdlSql);
        Assert.Equal(2, fx.Prompt.DdlAsked);
        Assert.Null(fx.Service.Transaction);
    }

    [Fact]
    public async Task Ddl_does_not_run_when_the_commit_before_it_fails()
    {
        var fx = new Fixture();
        fx.Provider.DdlCommits = true;
        var profile = await fx.OpenAsync();
        fx.Transaction.CommitError = new FakeDbException("ORA-02091");

        var result = await fx.Run(profile, DdlSql);

        Assert.False(result.IsSuccess);
        Assert.Empty(fx.Plain.Calls);
        Assert.Equal(ConsoleTransactionOutcome.CommitRefused, Assert.Single(fx.Ends).Outcome);
    }

    [Fact]
    public async Task Pending_ddl_keeps_other_connections_from_waiting_for_the_catalog()
    {
        var fx = new Fixture();
        var profile = fx.Add();
        await fx.Run(profile, DdlSql);

        var plan = await fx.Service.ExplainAsync(profile.Id, ReadSql, default);
        var edit = await fx.Service.PrepareEditAsync(
            profile.Id, new ConsoleEditSource("CLIENTES", [ConsoleEditSourceItem.Star]), new QueryResult(), default);

        Assert.Equal(ConsoleTransactionNote.StructureChanged, plan.Transaction);
        Assert.Equal(ConsoleEditRefusal.StructureChanged, edit.Refusal);
        Assert.Empty(fx.Plain.Calls);
        await fx.Service.CommitAsync();
        Assert.True((await fx.Service.ExplainAsync(profile.Id, ReadSql, default)).IsSuccess);
    }

    [Fact]
    public async Task A_write_on_another_connection_is_refused_and_a_read_runs_on_its_own()
    {
        var fx = new Fixture();
        await fx.OpenAsync();
        var other = fx.Add("ESTOQUE_HML");

        var write = await fx.Run(other, UpdateSql);
        var read = await fx.Run(other, ReadSql);

        Assert.Equal((RequestOutcome.Blocked, ConsoleTransactionNote.OtherConnection), (write.Outcome, write.Transaction));
        Assert.True(read.IsSuccess);
        Assert.False(read.InTransaction);
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
    }

    [Fact]
    public async Task A_provider_without_transactions_refuses_the_manual_mode()
    {
        var fx = new Fixture();
        var service = new ConsoleService(
            fx.Vault, fx.Connections, fx.Analyzer, new FakeProviderFactory(fx.Plain), fx.History, fx.Settings, fx.Confirmer,
            new ConsoleServiceOptions("Console"), fx.Time, NullLogger<ConsoleService>.Instance);
        var profile = fx.Add();

        var result = await service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = UpdateSql, Manual = true }, default);

        Assert.Equal(ConsoleTransactionNote.Unsupported, result.Transaction);
        Assert.Empty(fx.Plain.Calls);
    }

    [Theory]
    [InlineData(ConsoleTransactionCause.ConnectionChange)]
    [InlineData(ConsoleTransactionCause.ModeChange)]
    [InlineData(ConsoleTransactionCause.TabClose)]
    [InlineData(ConsoleTransactionCause.PageClose)]
    [InlineData(ConsoleTransactionCause.VaultLock)]
    [InlineData(ConsoleTransactionCause.AppClose)]
    public async Task Leaving_does_what_the_owner_answers(ConsoleTransactionCause cause)
    {
        foreach (var answer in new[] { ConsoleTransactionAnswer.Commit, ConsoleTransactionAnswer.Rollback, ConsoleTransactionAnswer.Cancel, ConsoleTransactionAnswer.None })
        {
            var fx = new Fixture();
            Assert.True(await fx.Service.LeaveAsync(cause));
            Assert.Empty(fx.Prompt.Asked);
            await fx.OpenAsync(answer);

            var leave = await fx.Service.LeaveAsync(cause);

            Assert.Equal(answer != ConsoleTransactionAnswer.Cancel, leave);
            var question = Assert.Single(fx.Prompt.Asked);
            Assert.True(question.CanCancel);
            Assert.Equal(cause, question.Cause);
            Assert.Equal(answer == ConsoleTransactionAnswer.Commit, fx.Transaction.Committed);
            Assert.Equal(answer is ConsoleTransactionAnswer.Rollback or ConsoleTransactionAnswer.None, fx.Transaction.RolledBack);
            Assert.Equal(answer == ConsoleTransactionAnswer.Cancel, fx.Service.Transaction is not null);
        }
    }

    [Fact]
    public async Task Leaving_stops_when_the_commit_chosen_fails()
    {
        var fx = new Fixture();
        await fx.OpenAsync();
        fx.Transaction.CommitError = new FakeDbException("ORA-02091");

        Assert.False(await fx.Service.LeaveAsync(ConsoleTransactionCause.ConnectionChange));
        Assert.Null(fx.Service.Transaction);
        Assert.True(await fx.Service.LeaveAsync(ConsoleTransactionCause.ConnectionChange));
    }

    [Theory]
    [InlineData(ConsoleTransactionCause.AutomaticVaultLock)]
    [InlineData(ConsoleTransactionCause.VaultLock)]
    public async Task A_vault_lock_without_an_answer_rolls_back_after_the_limit(ConsoleTransactionCause cause)
    {
        var fx = new Fixture();
        await fx.OpenAsync(answer: null);

        var leaving = fx.Service.LeaveAsync(cause);
        Assert.Equal(cause == ConsoleTransactionCause.VaultLock, Assert.Single(fx.Prompt.Asked).CanCancel);
        Assert.Equal(ConsoleService.AnswerTimeout, fx.Prompt.Asked[0].AnswerWithin);
        fx.Time.Advance(ConsoleService.AnswerTimeout - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.False(leaving.IsCompleted);
        Assert.True(fx.Transaction.IsOpen);

        fx.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await leaving.WaitAsync(RealLimit));
        Assert.True(fx.Transaction.RolledBack);
        Assert.False(fx.Transaction.Committed);
    }

    [Fact]
    public async Task An_automatic_lock_does_not_wait_forever_for_the_commit_chosen()
    {
        var fx = new Fixture();
        await fx.OpenAsync();
        var network = new TaskCompletionSource();
        fx.Transaction.CommitGate = network.Task;

        var leaving = fx.Service.LeaveAsync(ConsoleTransactionCause.AutomaticVaultLock);
        Assert.False(leaving.IsCompleted);
        fx.Time.Advance(TimeSpan.FromSeconds(15));

        Assert.True(await leaving.WaitAsync(RealLimit));
        network.SetResult();
        await WaitUntil(() => fx.Ends.Count == 1);
        Assert.Equal(ConsoleTransactionOutcome.Committed, fx.Ends[0].Outcome);
    }

    /// <summary>With the real analyzer: every Oracle statement that commits by itself asks first, or does not run at all.</summary>
    [Theory]
    [InlineData("TRUNCATE TABLE T")]
    [InlineData("GRANT SELECT ON T TO U")]
    [InlineData("REVOKE SELECT ON T FROM U")]
    [InlineData("COMMENT ON TABLE T IS 'x'")]
    [InlineData("RENAME T TO U")]
    [InlineData("DROP TABLE T")]
    [InlineData("ALTER TABLE T ADD C NUMBER")]
    [InlineData("CREATE OR REPLACE PROCEDURE P AS BEGIN NULL; END;")]
    [InlineData("ANALYZE TABLE T COMPUTE STATISTICS")]
    [InlineData("AUDIT SELECT ON T")]
    [InlineData("PURGE RECYCLEBIN")]
    [InlineData("FLASHBACK TABLE T TO BEFORE DROP")]
    [InlineData("ALTER SYSTEM FLUSH SHARED_POOL")]
    public async Task Oracle_statements_that_commit_never_join_the_transaction(string sql)
    {
        var fx = new Fixture();
        fx.Provider.DdlCommits = true;
        fx.Prompt.DdlAnswer = false;
        fx.Analyzer.Register(sql, new SqlAnalyzer().Analyze(sql, DatabaseKind.Oracle));
        var profile = await fx.OpenAsync();

        var result = await fx.Run(profile, sql);

        Assert.False(result.IsSuccess);
        Assert.True(fx.Prompt.DdlAsked == 1 || result.Reason is BlockReason.StatementNotAllowed or BlockReason.ParseError, result.Reason.ToString());
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
        Assert.NotNull(fx.Service.Transaction);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a INT)")]
    [InlineData("CREATE TEMPORARY TABLE t (a INT)")]
    [InlineData("CREATE TABLE t AS SELECT * FROM u")]
    [InlineData("ALTER TABLE t ADD c INT")]
    [InlineData("DROP TABLE t")]
    [InlineData("TRUNCATE t")]
    [InlineData("RENAME TABLE t TO u")]
    [InlineData("CREATE INDEX i ON t (a)")]
    [InlineData("GRANT SELECT ON t TO u")]
    [InlineData("REVOKE SELECT ON t FROM u")]
    [InlineData("CREATE USER u")]
    [InlineData("ALTER USER u ACCOUNT LOCK")]
    [InlineData("SET PASSWORD = 'x'")]
    [InlineData("ANALYZE TABLE t")]
    [InlineData("OPTIMIZE TABLE t")]
    [InlineData("REPAIR TABLE t")]
    [InlineData("CHECK TABLE t")]
    [InlineData("CACHE INDEX t IN c")]
    [InlineData("FLUSH TABLES")]
    [InlineData("RESET MASTER")]
    [InlineData("INSTALL PLUGIN p SONAME 'x'")]
    [InlineData("LOCK TABLES t WRITE")]
    [InlineData("UNLOCK TABLES")]
    [InlineData("START TRANSACTION")]
    [InlineData("SET autocommit = 1")]
    [InlineData("LOAD DATA INFILE 'x' INTO TABLE t")]
    public async Task MySql_statements_that_commit_never_join_the_transaction(string sql)
    {
        var fx = new Fixture();
        fx.Provider.DdlCommits = true;
        fx.Prompt.DdlAnswer = false;
        fx.Analyzer.Register(sql, new SqlAnalyzer().Analyze(sql, DatabaseKind.MySql));
        var profile = await fx.OpenAsync();

        var result = await fx.Run(profile, sql);

        Assert.False(result.IsSuccess);
        Assert.True(fx.Prompt.DdlAsked == 1 || result.Reason is BlockReason.StatementNotAllowed or BlockReason.ParseError, result.Reason.ToString());
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
        Assert.NotNull(fx.Service.Transaction);
    }

    [Fact]
    public async Task An_automatic_lock_cannot_be_cancelled()
    {
        var fx = new Fixture();
        await fx.OpenAsync(ConsoleTransactionAnswer.Cancel);

        Assert.True(await fx.Service.LeaveAsync(ConsoleTransactionCause.AutomaticVaultLock));
        Assert.True(fx.Transaction.RolledBack);
    }

    [Fact]
    public async Task An_automatic_lock_does_not_wait_for_an_older_question()
    {
        var fx = new Fixture();
        await fx.OpenAsync(answer: null);
        var closing = fx.Service.LeaveAsync(ConsoleTransactionCause.AppClose);
        fx.Time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(50);
        Assert.False(closing.IsCompleted);

        // Asked twice, the second one that can wait just gives up.
        Assert.False(await fx.Service.LeaveAsync(ConsoleTransactionCause.PageClose));

        var locking = fx.Service.LeaveAsync(ConsoleTransactionCause.AutomaticVaultLock);
        fx.Time.Advance(ConsoleService.AnswerTimeout);

        Assert.True(await locking.WaitAsync(RealLimit));
        Assert.True(await closing.WaitAsync(RealLimit));
        Assert.Single(fx.Prompt.Asked);
        Assert.True(fx.Transaction.RolledBack);
    }

    [Fact]
    public async Task A_lock_nobody_asked_about_still_leaves_nothing_open()
    {
        var fx = new Fixture();
        await fx.OpenAsync();

        fx.Vault.Lock();

        await WaitUntil(() => fx.Ends.Count == 1);
        Assert.True(fx.Transaction.RolledBack);
        Assert.Empty(fx.Prompt.Asked);
        Assert.Equal(ConsoleService.RollbackTool, fx.History.Entries[^1].Tool);
    }

    [Fact]
    public async Task A_lock_cancels_the_run_in_progress_and_rolls_back()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync(ConsoleTransactionAnswer.None);
        fx.Provider.OnRun = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new ExecutionResult();
        };
        var running = fx.Run(profile, DeleteSql);

        Assert.True(await fx.Service.LeaveAsync(ConsoleTransactionCause.AutomaticVaultLock).WaitAsync(RealLimit));

        Assert.Equal(RequestOutcome.Cancelled, (await running.WaitAsync(RealLimit)).Outcome);
        Assert.True(fx.Transaction.RolledBack);
        Assert.Null(fx.Service.Transaction);
    }

    [Fact]
    public async Task A_write_confirmed_after_the_vault_locked_does_not_run()
    {
        var fx = new Fixture();
        var profile = fx.Add(environment: EnvironmentKind.Production);
        await fx.Run(profile, UpdateSql);
        fx.Confirmer.Answer = () =>
        {
            fx.Vault.Lock();
            return true;
        };

        var result = await fx.Run(profile, DeleteSql);

        Assert.Equal(BlockReason.VaultLocked, result.Reason);
        await WaitUntil(() => fx.Transaction.RolledBack);
        Assert.DoesNotContain(DeleteSql, fx.Transaction.Pending);
        Assert.False(fx.Transaction.Committed);
    }

    [Fact]
    public async Task A_write_confirmed_after_the_transaction_ended_does_not_start_another()
    {
        var fx = new Fixture();
        var profile = fx.Add(environment: EnvironmentKind.Production);
        await fx.Run(profile, UpdateSql);
        fx.Confirmer.Answer = () =>
        {
            fx.Service.RollbackAsync().GetAwaiter().GetResult();
            return true;
        };

        var result = await fx.Run(profile, DeleteSql);

        Assert.False(result.IsSuccess);
        Assert.Equal(ConsoleTransactionNote.Ended, result.Transaction);
        Assert.Single(fx.Provider.Opened);
    }

    [Fact]
    public async Task Disposing_rolls_back()
    {
        var fx = new Fixture();
        await fx.OpenAsync();

        await fx.Service.DisposeAsync();

        Assert.True(fx.Transaction.RolledBack);
        Assert.Empty(fx.Prompt.Asked);
    }

    [Fact]
    public async Task A_transaction_open_for_too_long_is_reported_once()
    {
        var fx = new Fixture();
        await fx.OpenAsync();
        var changes = 0;
        fx.Service.TransactionChanged += (_, _) => changes++;

        fx.Time.Advance(ConsoleService.LongTransactionAfter - TimeSpan.FromSeconds(1));
        Assert.False(fx.Service.Transaction!.IsLong);
        Assert.Equal(0, changes);

        fx.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(fx.Service.Transaction!.IsLong);
        Assert.Equal(1, changes);
        Assert.Equal(ConsoleService.LongTransactionAfter, fx.Service.TransactionAge);

        // The timer of one that ended does not touch the next.
        await fx.Service.CommitAsync();
        Assert.Equal(TimeSpan.Zero, fx.Service.TransactionAge);
        await fx.Run(fx.Connections.GetAll()[0], UpdateSql);
        fx.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(fx.Service.Transaction!.IsLong);
    }

    private static async Task<(ConsoleEditPlan Plan, ConsoleEditBatch Batch)> PrepareEdits(Fixture fx, ConnectionProfile profile)
    {
        fx.Plain.Description = new TableDescription
        {
            Schema = "APP",
            Name = "CLIENTES",
            Type = "TABLE",
            PrimaryKey = ["ID"],
            Columns =
            [
                new ColumnDescription { Name = "ID", DataType = "NUMBER", Precision = 10, Scale = 0 },
                new ColumnDescription { Name = "NOME", DataType = "VARCHAR2", Length = 50, IsNullable = true },
            ],
        };
        var rows = new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2")],
            Rows = [[1m, "Ana"], [2m, "Bia"]],
        };
        var plan = await fx.Service.PrepareEditAsync(profile.Id, new ConsoleEditSource("CLIENTES", [ConsoleEditSourceItem.Star]), rows, default);
        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        var build = ConsoleEditSql.Build(
            plan,
            rows,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(1, "Valor secreto A")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, 1, [new(1, "Valor secreto B")]),
            ],
            CultureInfo.GetCultureInfo("pt-BR"));
        return (plan, build.Batch!);
    }

    [Fact]
    public async Task Grid_changes_join_the_open_transaction()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        var (plan, batch) = await PrepareEdits(fx, profile);

        var saved = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.True(saved.IsSuccess);
        Assert.True(saved.InTransaction);
        Assert.Equal(3, fx.Transaction.Pending.Count);
        Assert.False(fx.Transaction.Committed);
        Assert.Null(fx.Plain.LastConfirmation);
        Assert.Equal(2, fx.History.Entries[^1].AffectedRows);
        Assert.DoesNotContain("secreto", Encoding.UTF8.GetString(fx.History.Entries[^1].EncryptedSql!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grid_changes_that_miss_a_row_undo_only_themselves()
    {
        var fx = new Fixture();
        var profile = await fx.OpenAsync();
        var (plan, batch) = await PrepareEdits(fx, profile);
        fx.Provider.OnRun = (_, _, _) => Task.FromResult(new ExecutionResult
        {
            Statements = [new StatementResult { AffectedRows = 1 }, new StatementResult { Index = 1, AffectedRows = 0 }],
        });

        var saved = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.Equal((false, 1, 0, true), (saved.IsSuccess, saved.FailedChange, saved.FailedRows, saved.InTransaction));
        Assert.Equal([UpdateSql], fx.Transaction.Pending);
        Assert.NotNull(fx.Service.Transaction);
    }

    [Fact]
    public async Task Grid_changes_in_the_manual_mode_open_the_transaction()
    {
        var fx = new Fixture();
        var (plan, batch) = await PrepareEdits(fx, fx.Add());

        var saved = await fx.Service.SaveEditsAsync(plan, batch, default, manual: true);

        Assert.Equal((true, true, ConsoleTransactionNote.Opened), (saved.IsSuccess, saved.InTransaction, saved.Transaction));
        Assert.Equal(WriteUser, fx.Transaction.Profile.Username);
        Assert.NotNull(fx.Service.Transaction);
        Assert.Null(fx.Plain.LastConfirmation);
    }
}
