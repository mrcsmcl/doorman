namespace Doorman.Gateway.Tests;

using System.Text;
using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>
/// The Console service (phase 4.0): owner-only rules, credentials per read or write, production confirmation, masking with
/// the reveal seam, Console limits and the history.
/// </summary>
public sealed class ConsoleServiceTests
{
    private const string ReadSql = "SELECT * FROM CLIENTES";
    private const string UpdateSql = "UPDATE CLIENTES SET ATIVO = 1";
    private const string MainUser = "user";
    private const string MainPassword = "senha-leitura";
    private const string WriteUser = "CONSOLE_ESCRITA";
    private const string WritePassword = "senha-escrita";
    private const string ClientName = "Console (teste)";

    private sealed class Fixture
    {
        public Fixture()
        {
            Time = new FakeTimeProvider(GatewayFixture.Start);
            Service = new ConsoleService(
                Vault,
                Connections,
                Analyzer,
                new FakeProviderFactory(Provider),
                History,
                Settings,
                Confirmer,
                new ConsoleServiceOptions(ClientName),
                Time,
                NullLogger<ConsoleService>.Instance);
            Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "CLIENTES"));
            Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "CLIENTES")));
        }

        public FakeTimeProvider Time { get; }

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public FakeAnalyzer Analyzer { get; } = new();

        public FakeProvider Provider { get; } = new();

        public FakeHistory History { get; } = new();

        public FakeSettings Settings { get; } = new();

        public FakeConfirmer Confirmer { get; } = new();

        public ConsoleService Service { get; }

        /// <summary>
        /// A connection the AIs could not use at all: disabled, read-only permissions, blocked table, reads needing approval.
        /// None of that applies to the Console.
        /// </summary>
        public ConnectionProfile AddConnection(
            EnvironmentKind environment = EnvironmentKind.Development, string? writeUser = WriteUser, ConnectionRules? rules = null)
        {
            var profile = GatewayFixture.NewProfile(
                enabled: false,
                environment: environment,
                encryptedPassword: Vault.Encrypt(MainPassword),
                rules: rules ?? new ConnectionRules
                {
                    BlockedTables = ["CLIENTES"],
                    RequireApprovalForReads = true,
                    MaxRows = 5,
                    TimeoutSeconds = 3,
                    MaxAffectedRows = 1,
                    MaskedColumnPatterns = [],
                }) with
            {
                WriteUsername = writeUser,
                EncryptedWritePassword = writeUser is null ? null : Vault.Encrypt(WritePassword),
            };
            Connections.Add(profile);
            return profile;
        }

        public Task<ConsoleResult> Run(ConnectionProfile profile, string sql, params string[] revealed) =>
            Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = sql, RevealedColumns = revealed }, default);
    }

    private sealed class FakeConfirmer : IConsoleWriteConfirmer
    {
        public bool Answer { get; set; } = true;

        public List<ConsoleWriteConfirmation> Asked { get; } = [];

        public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken)
        {
            Asked.Add(confirmation);
            return Task.FromResult(Answer);
        }
    }

    private static QueryResult Rows(params (string Column, object? Value)[] cells) =>
        new()
        {
            Columns = cells.Select(cell => new ColumnInfo(cell.Column, "VARCHAR2")).ToArray(),
            Rows = [cells.Select(cell => cell.Value).ToArray()],
        };

    [Fact]
    public async Task Read_runs_read_only_as_the_main_user_ignoring_the_AI_rules()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        var result = await fx.Run(profile, ReadSql);

        Assert.True(result.IsSuccess);
        Assert.False(result.IsWrite);
        var call = Assert.Single(fx.Provider.Calls);
        Assert.Equal(nameof(IDatabaseProvider.ExecuteAsync), call.Method);
        Assert.Equal(MainUser, call.Profile.Username);
        Assert.Equal(MainPassword, call.Password);
        Assert.Null(call.Profile.WriteUsername);
        Assert.Null(call.Profile.EncryptedWritePassword);
        Assert.True(Assert.Single(fx.Provider.Requests).ReadOnly);
        Assert.Empty(fx.Confirmer.Asked);
    }

    [Fact]
    public async Task Write_runs_in_a_transaction_as_the_write_user()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        var result = await fx.Run(profile, UpdateSql);

        Assert.True(result.IsSuccess);
        Assert.True(result.IsWrite);
        var call = Assert.Single(fx.Provider.Calls);
        Assert.Equal(WriteUser, call.Profile.Username);
        Assert.Equal(WritePassword, call.Password);
        Assert.False(call.Profile.UseWallet);
        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
        Assert.Empty(fx.Confirmer.Asked);
    }

    [Fact]
    public async Task Write_without_a_write_user_runs_as_the_main_user()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(writeUser: null);

        Assert.True((await fx.Run(profile, UpdateSql)).IsSuccess);

        var call = Assert.Single(fx.Provider.Calls);
        Assert.Equal(MainUser, call.Profile.Username);
        Assert.Equal(MainPassword, call.Password);
        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
    }

    [Theory]
    [InlineData(StatementKind.Execute)]
    [InlineData(StatementKind.ProceduralBlock)]
    [InlineData(StatementKind.Ddl)]
    public async Task Anything_but_a_plain_read_is_a_write(StatementKind kind)
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        const string sql = "CODE";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(kind, sql)));

        var result = await fx.Run(profile, sql);

        Assert.True(result.IsWrite);
        Assert.Equal(WriteUser, Assert.Single(fx.Provider.Calls).Profile.Username);
        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
    }

    [Fact]
    public async Task Locking_read_and_mixed_batch_are_writes()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        const string locking = "SELECT * FROM CLIENTES FOR UPDATE";
        const string mixed = "SELECT 1; UPDATE CLIENTES SET ATIVO = 1";
        fx.Analyzer.Register(locking, Analyses.Of(Analyses.Statement(StatementKind.Select, locking, rowLocking: true)));
        fx.Analyzer.Register(mixed, Analyses.Of(
            Analyses.Statement(StatementKind.Select, "SELECT 1"),
            Analyses.Statement(StatementKind.Update, "UPDATE CLIENTES SET ATIVO = 1")));

        Assert.True((await fx.Run(profile, locking)).IsWrite);
        Assert.True((await fx.Run(profile, mixed)).IsWrite);

        Assert.All(fx.Provider.Requests, request => Assert.False(request.ReadOnly));
        Assert.All(fx.Provider.Calls, call => Assert.Equal(WriteUser, call.Profile.Username));
    }

    [Fact]
    public async Task Statements_the_analyzer_flagged_but_providers_run_are_writes()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        const string sql = "SELECT pg_sleep(1)";
        fx.Analyzer.Register(sql, new SqlAnalysis
        {
            Statements = [Analyses.Statement(StatementKind.Select, sql)],
            Error = "Function not allowed.",
            ErrorReason = BlockReason.StatementNotAllowed,
        });

        var result = await fx.Run(profile, sql);

        Assert.True(result.IsSuccess);
        Assert.True(result.IsWrite);
        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
        Assert.Equal(WriteUser, Assert.Single(fx.Provider.Calls).Profile.Username);
    }

    [Fact]
    public async Task Parse_error_runs_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        var result = await fx.Run(profile, "SELEC * FRM");

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.ParseError, result.Reason);
        Assert.Empty(fx.Provider.Calls);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(BlockReason.ParseError, entry.Reason);
        Assert.Null(entry.ReasonDetail);
    }

    [Theory]
    [InlineData(StatementKind.TransactionControl)]
    [InlineData(StatementKind.Other)]
    public async Task Statements_providers_never_run_are_refused(StatementKind kind)
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);
        const string sql = "COMMIT";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(kind, sql)));

        var result = await fx.Run(profile, sql);

        Assert.Equal(BlockReason.StatementNotAllowed, result.Reason);
        Assert.Equal(kind.ToString(), result.Detail);
        Assert.Empty(fx.Provider.Calls);
        Assert.Empty(fx.Confirmer.Asked);
    }

    [Fact]
    public async Task Production_write_runs_after_confirmation_with_the_SQL()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);

        var result = await fx.Run(profile, UpdateSql);

        Assert.True(result.IsSuccess);
        var asked = Assert.Single(fx.Confirmer.Asked);
        Assert.Equal(UpdateSql, asked.Sql);
        Assert.Equal(profile.Name, asked.ConnectionName);
        Assert.Equal(EnvironmentKind.Production, asked.Environment);
        Assert.Equal([StatementKind.Update], asked.Operations);
        Assert.Equal(WriteUser, Assert.Single(fx.Provider.Calls).Profile.Username);
        Assert.Equal(RequestOutcome.Executed, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task Production_write_denied_runs_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);
        fx.Confirmer.Answer = false;

        var result = await fx.Run(profile, UpdateSql);

        Assert.Equal(RequestOutcome.Denied, result.Outcome);
        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
        Assert.Single(fx.Confirmer.Asked);
        Assert.Empty(fx.Provider.Calls);
        Assert.Equal(0, fx.Vault.DecryptCalls);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOutcome.Denied, entry.Outcome);
        Assert.Equal(BlockReason.ApprovalDenied, entry.Reason);
    }

    [Fact]
    public async Task Confirmer_that_throws_runs_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);
        var service = new ConsoleService(
            fx.Vault, fx.Connections, fx.Analyzer, new FakeProviderFactory(fx.Provider), fx.History, fx.Settings,
            new ThrowingConfirmer(), new ConsoleServiceOptions(ClientName), fx.Time, NullLogger<ConsoleService>.Instance);

        var result = await service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = UpdateSql }, default);

        Assert.False(result.IsSuccess);
        Assert.Empty(fx.Provider.Calls);
    }

    private sealed class ThrowingConfirmer : IConsoleWriteConfirmer
    {
        public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No window.");
    }

    [Theory]
    [InlineData(EnvironmentKind.Development)]
    [InlineData(EnvironmentKind.Staging)]
    public async Task Writes_outside_production_are_not_confirmed(EnvironmentKind environment)
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(environment);

        Assert.True((await fx.Run(profile, UpdateSql)).IsSuccess);
        Assert.Empty(fx.Confirmer.Asked);
    }

    [Fact]
    public async Task Production_read_is_not_confirmed()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);

        Assert.True((await fx.Run(profile, ReadSql)).IsSuccess);
        Assert.Empty(fx.Confirmer.Asked);
    }

    [Fact]
    public async Task Locked_vault_runs_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Vault.Lock();

        var result = await fx.Run(profile, ReadSql);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.VaultLocked, result.Reason);
        Assert.Empty(fx.Provider.Calls);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(BlockReason.VaultLocked, entry.Reason);
        Assert.Null(entry.EncryptedSql);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
    }

    [Fact]
    public async Task Unknown_connection_runs_nothing()
    {
        var fx = new Fixture();

        var result = await fx.Service.ExecuteAsync(new ConsoleRequest { ConnectionId = Guid.NewGuid(), Sql = ReadSql }, default);

        Assert.Equal(BlockReason.UnknownConnection, result.Reason);
        Assert.Empty(fx.Provider.Calls);
    }

    [Fact]
    public async Task Console_limits_come_from_the_settings_not_from_the_connection()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Settings.Current = fx.Settings.Current with { ConsoleMaxRows = 2500, ConsoleTimeoutSeconds = 120 };

        await fx.Run(profile, UpdateSql);

        var request = Assert.Single(fx.Provider.Requests);
        Assert.Equal(2500, request.MaxRows);
        Assert.Equal(120, request.TimeoutSeconds);
        Assert.Equal(int.MaxValue, request.MaxAffectedRows);
        Assert.Equal(0, request.SampleRows);
    }

    [Fact]
    public async Task Default_limits_are_1000_rows()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        await fx.Run(profile, ReadSql);

        Assert.Equal(1000, Assert.Single(fx.Provider.Requests).MaxRows);
    }

    [Fact]
    public async Task Timeout_is_reported_as_such()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Settings.Current = fx.Settings.Current with { ConsoleTimeoutSeconds = 10 };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Provider.OnExecute = async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ExecutionResult();
        };

        var running = fx.Run(profile, ReadSql);
        await started.Task;
        fx.Time.Advance(TimeSpan.FromSeconds(16));
        var result = await running;

        Assert.Equal(RequestOutcome.Failed, result.Outcome);
        Assert.Equal(BlockReason.Timeout, result.Reason);
        Assert.Equal(BlockReason.Timeout, Assert.Single(fx.History.Entries).Reason);
    }

    [Fact]
    public async Task Cancellation_by_the_caller_is_reported_as_such()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        using var cts = new CancellationTokenSource();
        fx.Provider.OnExecute = (_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new ExecutionResult());
        };

        var result = await fx.Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = ReadSql }, cts.Token);

        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Equal(BlockReason.CancelledByUser, result.Reason);
    }

    [Fact]
    public async Task Database_error_goes_to_the_page_and_encrypted_to_the_history()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Provider.OnExecute = (_, _) => throw new FakeDbException("ORA-00942: tabela não existe");

        var result = await fx.Run(profile, ReadSql);

        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Equal("ORA-00942: tabela não existe", result.Detail);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Null(entry.ReasonDetail);
        Assert.Equal("ORA-00942: tabela não existe", Decrypt(entry.EncryptedError));
    }

    private sealed class FakeDbException(string message) : System.Data.Common.DbException(message);

    [Fact]
    public async Task Results_are_masked_by_column_pattern_and_by_value_kind()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(rules: new ConnectionRules
        {
            MaskedColumnPatterns = ["*CPF*"],
            MaskedValueKinds = SensitiveValueKind.Email,
        });
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Kind = StatementKind.Select, Result = Rows(("CPF", "123"), ("CONTATO", "ana@db.local"), ("CIDADE", "Lins")) }],
        };

        var result = await fx.Run(profile, ReadSql);

        var rows = Assert.Single(result.Execution!.Statements).Result!;
        Assert.Equal(["***", "***@***", "Lins"], rows.Rows[0]);
        Assert.Equal(["CPF", "CONTATO"], rows.MaskedColumns);
    }

    [Fact]
    public async Task Revealed_columns_are_not_masked_and_the_others_still_are()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(rules: new ConnectionRules
        {
            MaskedColumnPatterns = ["*CPF*", "NOME"],
            MaskedValueKinds = SensitiveValueKind.Email,
        });
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult
            {
                Kind = StatementKind.Select,
                Result = Rows(("CPF", "123"), ("NOME", "Ana"), ("CONTATO", "ana@db.local"), ("OUTRO", "bia@db.local")),
            }],
        };

        var result = await fx.Run(profile, ReadSql, "cpf", "Contato");

        var rows = Assert.Single(result.Execution!.Statements).Result!;
        Assert.Equal(["123", "***", "ana@db.local", "***@***"], rows.Rows[0]);
        Assert.Equal(["NOME", "OUTRO"], rows.MaskedColumns);
    }

    [Fact]
    public async Task Write_results_are_masked_too()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(rules: new ConnectionRules { MaskedColumnPatterns = ["NOME"] });
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult { Kind = StatementKind.Update, AffectedRows = 500 },
                new StatementResult { Index = 1, Kind = StatementKind.Select, Result = Rows(("NOME", "Ana")) },
            ],
            Committed = true,
        };

        var result = await fx.Run(profile, UpdateSql);

        Assert.Equal("***", result.Execution!.Statements[1].Result!.Rows[0][0]);
        Assert.Equal(500, result.Execution.Statements[0].AffectedRows);
        Assert.True(result.Execution.Committed);
    }

    [Fact]
    public async Task History_records_the_console_without_values()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(rules: new ConnectionRules { MaskedColumnPatterns = [] });
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult { Kind = StatementKind.Select, Result = Rows(("NOME", "VALOR-SECRETO")) },
                new StatementResult { Index = 1, Kind = StatementKind.Update, AffectedRows = 3 },
            ],
        };

        await fx.Run(profile, UpdateSql);

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
        Assert.Equal(ClientName, entry.ClientName);
        Assert.Null(entry.ClientId);
        Assert.Equal(ConsoleService.ExecuteTool, entry.Tool);
        Assert.Equal(profile.Id, entry.ConnectionId);
        Assert.Equal(profile.Name, entry.ConnectionName);
        Assert.Equal("Update", entry.Operations);
        Assert.Equal(1, entry.RowCount);
        Assert.Equal(3, entry.AffectedRows);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(UpdateSql, Decrypt(entry.EncryptedSql));
        Assert.Null(entry.EncryptedError);
        Assert.Null(entry.ReasonDetail);
        Assert.DoesNotContain("VALOR-SECRETO", EveryText(entry));
        Assert.DoesNotContain(MainPassword, EveryText(entry));
        Assert.DoesNotContain(WritePassword, EveryText(entry));
    }

    [Fact]
    public void Reveal_is_recorded_with_the_column_name_only()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        Assert.True(fx.Service.RecordReveal(profile.Id, "CPF"));

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(ConsoleService.RevealTool, entry.Tool);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
        Assert.Equal(ClientName, entry.ClientName);
        Assert.Equal("CPF", entry.ReasonDetail);
        Assert.Equal(profile.Name, entry.ConnectionName);
        Assert.Null(entry.EncryptedSql);
        Assert.Null(entry.EncryptedError);
        Assert.Null(entry.RowCount);
        Assert.Empty(fx.Provider.Calls);
    }

    [Fact]
    public void Reveal_is_not_recorded_while_locked()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Vault.Lock();

        Assert.False(fx.Service.RecordReveal(profile.Id, "CPF"));
        Assert.Empty(fx.History.Entries);
    }

    [Fact]
    public void IsWrite_follows_the_analyzer()
    {
        var fx = new Fixture();

        Assert.False(fx.Service.IsWrite(ReadSql, DatabaseKind.Oracle));
        Assert.True(fx.Service.IsWrite(UpdateSql, DatabaseKind.Oracle));
        Assert.True(fx.Service.IsWrite("not sql", DatabaseKind.Oracle));
    }

    private static readonly TableDescription Clientes = new()
    {
        Schema = "VENDAS",
        Name = "CLIENTES",
        Type = "TABLE",
        Columns =
        [
            new ColumnDescription { Name = "ID", DataType = "NUMBER", Scale = 0 },
            new ColumnDescription { Name = "NOME", DataType = "VARCHAR2", Length = 60 },
        ],
        PrimaryKey = ["ID"],
    };

    private static readonly QueryResult ClientesRows = new()
    {
        Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2")],
        Rows = [[1m, "Ana"], [2m, "Bia"]],
    };

    private static async Task<(ConsoleEditPlan Plan, ConsoleEditBatch Batch)> PrepareTwoUpdates(Fixture fx, ConnectionProfile profile)
    {
        fx.Provider.Description = Clientes;
        var plan = await fx.Service.PrepareEditAsync(
            profile.Id, new ConsoleEditSource("CLIENTES", [ConsoleEditSourceItem.Star]), ClientesRows, default);
        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        var build = ConsoleEditSql.Build(
            plan,
            ClientesRows,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(1, "Valor secreto A")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, 1, [new(1, "Valor secreto B")]),
            ],
            System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
        fx.Provider.Calls.Clear();
        fx.Provider.Requests.Clear();
        fx.History.Clear();
        return (plan, build.Batch!);
    }

    private static ExecutionResult Affected(params int[] rows) => new()
    {
        Statements = rows.Select((count, index) => new StatementResult { Index = index, Kind = StatementKind.Update, AffectedRows = count }).ToArray(),
    };

    [Fact]
    public async Task Prepare_edit_describes_as_the_main_user_and_records_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Provider.Description = Clientes;

        var plan = await fx.Service.PrepareEditAsync(
            profile.Id, new ConsoleEditSource("CLIENTES", [ConsoleEditSourceItem.Star]), ClientesRows, default);

        Assert.True(plan.CanEdit);
        Assert.Equal([0], plan.Key);
        Assert.Equal(["CLIENTES"], fx.Provider.DescribeCalls);
        Assert.All(fx.Provider.Calls, call => Assert.Equal(MainUser, call.Profile.Username));
        Assert.All(fx.Provider.Requests, request => Assert.True(request.ReadOnly));
        Assert.Empty(fx.History.Entries);
    }

    [Fact]
    public async Task Prepare_edit_refuses_when_locked_unknown_or_missing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var source = new ConsoleEditSource("CLIENTES", [ConsoleEditSourceItem.Star]);

        Assert.Equal(ConsoleEditRefusal.UnknownConnection, (await fx.Service.PrepareEditAsync(Guid.NewGuid(), source, ClientesRows, default)).Refusal);
        Assert.Equal(ConsoleEditRefusal.TableNotFound, (await fx.Service.PrepareEditAsync(profile.Id, source, ClientesRows, default)).Refusal);
        fx.Vault.State = VaultState.Locked;
        Assert.Equal(ConsoleEditRefusal.VaultLocked, (await fx.Service.PrepareEditAsync(profile.Id, source, ClientesRows, default)).Refusal);
    }

    [Fact]
    public async Task Saving_edits_runs_one_transaction_as_the_write_user_and_keeps_no_values()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var (plan, batch) = await PrepareTwoUpdates(fx, profile);
        fx.Provider.Result = Affected(1, 1);

        var result = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.True(result.IsSuccess);
        var call = Assert.Single(fx.Provider.Calls, call => call.Method == nameof(FakeProvider.ExecuteWithConfirmationAsync));
        Assert.Equal(WriteUser, call.Profile.Username);
        Assert.Equal(WritePassword, call.Password);
        var request = Assert.Single(fx.Provider.Requests);
        Assert.False(request.ReadOnly);
        Assert.Equal(batch.Statements, request.Statements);
        Assert.Equal("Valor secreto A", request.Parameters["p1"]);
        Assert.True(fx.Provider.LastConfirmation);

        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(2, entry.AffectedRows);
        Assert.DoesNotContain("secreto", EveryText(entry), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_statement_that_does_not_touch_exactly_one_row_rolls_everything_back(int rows)
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var (plan, batch) = await PrepareTwoUpdates(fx, profile);
        fx.Provider.Result = Affected(1, rows);

        var result = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.False(result.IsSuccess);
        Assert.False(fx.Provider.LastConfirmation);
        Assert.Equal(1, result.FailedChange);
        Assert.Equal(rows, result.FailedRows);
        Assert.Equal(RequestOutcome.Failed, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task The_failed_row_is_the_change_sent_not_the_statement_run()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var (plan, _) = await PrepareTwoUpdates(fx, profile);

        // Sent as [insert, update]; run as [update, insert].
        var batch = ConsoleEditSql.Build(
            plan,
            ClientesRows,
            [
                new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(0, "3"), new(1, "Caio")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(1, "Ana Maria")]),
            ],
            System.Globalization.CultureInfo.GetCultureInfo("pt-BR")).Batch!;
        Assert.Equal([1, 0], batch.Changes);
        fx.Provider.Result = Affected(1, 0);

        var result = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.Equal(0, result.FailedChange);
        Assert.Equal(0, result.FailedRows);
    }

    [Fact]
    public async Task Production_edits_denied_run_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(EnvironmentKind.Production);
        var (plan, batch) = await PrepareTwoUpdates(fx, profile);
        fx.Confirmer.Answer = false;

        var result = await fx.Service.SaveEditsAsync(plan, batch, default);

        Assert.Equal(BlockReason.ApprovalDenied, result.Reason);
        Assert.Equal(batch.Sql, Assert.Single(fx.Confirmer.Asked).Sql);
        Assert.Empty(fx.Provider.Calls);
        Assert.Equal(RequestOutcome.Denied, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task A_refused_plan_saves_nothing()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var (plan, batch) = await PrepareTwoUpdates(fx, profile);

        var result = await fx.Service.SaveEditsAsync(plan with { Refusal = ConsoleEditRefusal.NoPrimaryKey }, batch, default);

        Assert.Equal(BlockReason.StatementNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.Calls);
    }

    private static string? Decrypt(byte[]? data) =>
        data is null ? null : Encoding.UTF8.GetString(data, 4, data.Length - 4);

    /// <summary>Every text the entry holds, with its encrypted fields decrypted.</summary>
    private static string EveryText(HistoryEntry entry) =>
        string.Join(
            "|",
            entry.ClientName,
            entry.ConnectionName,
            entry.Tool,
            entry.Operations,
            entry.ReasonDetail,
            Decrypt(entry.EncryptedSql),
            Decrypt(entry.EncryptedError));

    // Phase 4.1: parameters, "Buscar mais", cancellation, error place and the plan.

    [Fact]
    public async Task Parameters_reach_the_provider_as_values_to_bind()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var values = new Dictionary<string, object?> { ["id"] = 42L, ["nome"] = "Ana" };

        var result = await fx.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = profile.Id, Sql = ReadSql, Parameters = values }, default);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(fx.Provider.Requests);
        Assert.Equal(42L, request.Parameters["id"]);
        Assert.Equal("Ana", request.Parameters["nome"]);
        Assert.Equal(ReadSql, Assert.Single(request.Statements).Text);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(ConsoleService.ExecuteTool, entry.Tool);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
    }

    [Theory]
    [InlineData(5000, 5000)]
    [InlineData(0, 1)]
    [InlineData(int.MaxValue, ConsoleService.MaxRowsCeiling)]
    public async Task Fetching_more_asks_for_more_rows_up_to_the_ceiling(int asked, int expected)
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();

        var result = await fx.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = profile.Id, Sql = ReadSql, MaxRows = asked }, default);

        Assert.Equal(expected, Assert.Single(fx.Provider.Requests).MaxRows);
        Assert.Equal(expected, result.MaxRows);
    }

    [Fact]
    public async Task Cancel_while_the_command_runs_cancels_the_provider_token()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        fx.Provider.OnExecute = async (_, token) =>
        {
            seen = token;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ExecutionResult();
        };
        using var cts = new CancellationTokenSource();

        var running = fx.Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = ReadSql }, cts.Token);
        await started.Task;
        cts.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(seen.IsCancellationRequested);
        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Equal(BlockReason.CancelledByUser, result.Reason);
        Assert.Equal(RequestOutcome.Cancelled, Assert.Single(fx.History.Entries).Outcome);
    }

    [Fact]
    public async Task Driver_error_raised_by_a_cancel_counts_as_cancelled()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        using var cts = new CancellationTokenSource();
        fx.Provider.OnExecute = (_, _) =>
        {
            cts.Cancel();
            throw new FakeDbException("Operation cancelled by user.");
        };

        var result = await fx.Service.ExecuteAsync(new ConsoleRequest { ConnectionId = profile.Id, Sql = ReadSql }, cts.Token);

        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Detail);
    }

    [Fact]
    public async Task Database_error_says_which_statement_and_line_failed()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Provider.OnExecute = (_, _) =>
        {
            var error = new FakeDbException("Invalid column name 'X'.");
            error.Data["Doorman.StatementIndex"] = 1;
            error.Data["Doorman.ErrorLine"] = 3;
            throw error;
        };

        var result = await fx.Run(profile, ReadSql);

        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Equal(1, result.ErrorStatement);
        Assert.Equal(3, result.ErrorLine);
        Assert.Null(result.ErrorPosition);
    }

    [Fact]
    public async Task Plan_of_one_read_runs_as_the_main_user_and_goes_to_the_history()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection();
        fx.Provider.Plan = new QueryResult { Columns = [new ColumnInfo("PLAN", "TEXT")], Rows = [["TABLE ACCESS FULL CLIENTES"]] };

        var result = await fx.Service.ExplainAsync(profile.Id, ReadSql, default);

        Assert.True(result.IsSuccess);
        Assert.Equal("TABLE ACCESS FULL CLIENTES", result.Plan!.Rows[0][0]);
        var call = Assert.Single(fx.Provider.Calls);
        Assert.Equal(nameof(IDatabaseProvider.ExplainAsync), call.Method);
        Assert.Equal(MainUser, call.Profile.Username);
        Assert.Equal(MainPassword, call.Password);
        var entry = Assert.Single(fx.History.Entries);
        Assert.Equal(ConsoleService.ExplainTool, entry.Tool);
        Assert.Equal(RequestOrigin.Console, entry.Origin);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
    }

    [Fact]
    public async Task Plan_is_refused_for_writes_and_when_the_vault_is_locked()
    {
        var fx = new Fixture();
        var profile = fx.AddConnection(environment: EnvironmentKind.Production);

        var write = await fx.Service.ExplainAsync(profile.Id, UpdateSql, default);
        fx.Vault.Lock();
        var locked = await fx.Service.ExplainAsync(profile.Id, ReadSql, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, write.Reason);
        Assert.Equal(BlockReason.VaultLocked, locked.Reason);
        Assert.Empty(fx.Provider.Calls);
        Assert.Empty(fx.Confirmer.Asked);
    }
}
