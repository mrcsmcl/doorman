using System.Diagnostics;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// The Console (phase 4.1) end to end on LocalDB: the real ConsoleService, analyzer, statement locator and SQL Server
/// provider. A script gives one result per statement; the statement under the cursor runs with bound parameters; database
/// errors point at the statement and line; Cancel stops the command in the server; "Buscar mais" reads more rows; the plan
/// comes from the existing explain; production writes wait for the confirmation; masking applies.
/// </summary>
public sealed partial class ConsoleLocalDbTests
{
    // Billions of rows, each one computed (a plain COUNT of a cross join is answered without reading them).
    private const string LongRead =
        "SELECT SUM(CAST(CHECKSUM(a.object_id, b.object_id, c.object_id) AS BIGINT)) AS N " +
        "FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c";

    private sealed class Harness
    {
        public Harness()
        {
            Service = new ConsoleService(
                Vault,
                Connections,
                new SqlAnalyzer(),
                new SqlServerOnly(),
                History,
                Settings,
                Confirmer,
                new ConsoleServiceOptions("Você (Console)"),
                TimeProvider.System,
                NullLogger<ConsoleService>.Instance);
        }

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public FakeHistory History { get; } = new();

        public FakeSettings Settings { get; } = new();

        public Confirmer Confirmer { get; } = new();

        public ConsoleService Service { get; }

        public ConnectionProfile Add(TempDatabase db, EnvironmentKind environment = EnvironmentKind.Development, ConnectionRules? rules = null)
        {
            var profile = new ConnectionProfile
            {
                Name = "LOCALDB_CONSOLE",
                Kind = DatabaseKind.SqlServer,
                DataSource = LocalDb.Instance,
                Database = db.Name,
                UseWindowsAuthentication = true,
                Environment = environment,
                Rules = rules ?? new ConnectionRules(),
            };
            Connections.Add(profile);
            return profile;
        }

        public Task<ConsoleResult> Run(
            ConnectionProfile profile, string sql, IReadOnlyDictionary<string, object?>? parameters = null, int? maxRows = null,
            CancellationToken token = default) =>
            Service.ExecuteAsync(
                new ConsoleRequest
                {
                    ConnectionId = profile.Id,
                    Sql = sql,
                    Parameters = parameters ?? new Dictionary<string, object?>(),
                    MaxRows = maxRows,
                },
                token);
    }

    private sealed class Confirmer : IConsoleWriteConfirmer
    {
        public bool Answer { get; set; }

        public int Asked { get; private set; }

        public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(Answer);
        }
    }

    private sealed class SqlServerOnly : IDatabaseProviderFactory
    {
        private readonly SqlServerProvider _provider = new();

        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.SqlServer];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.SqlServer ? _provider : throw new NotSupportedException();
    }

    [LocalDbFact]
    public async Task A_script_gives_one_result_per_statement_and_commits()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        const string script = "SELECT ID, NAME FROM ITEMS ORDER BY ID;\nUPDATE ITEMS SET NAME = N'z' WHERE ID = 1;\nSELECT COUNT(*) AS N FROM ITEMS";

        var result = await harness.Run(profile, script);

        Assert.True(result.IsSuccess, result.Detail);
        Assert.True(result.IsWrite);
        var statements = result.Execution!.Statements;
        Assert.Equal(3, statements.Count);
        Assert.Equal(3, statements[0].Result!.Rows.Count);
        Assert.Equal(1, statements[1].AffectedRows);
        Assert.Null(statements[1].Result);
        Assert.Equal(3L, Convert.ToInt64(statements[2].Result!.Rows[0][0]));
        Assert.True(result.Execution.Committed);
        Assert.Equal("z", await db.NameAsync(1));
        Assert.Equal(RequestOrigin.Console, Assert.Single(harness.History.Entries).Origin);
    }

    [LocalDbFact]
    public async Task The_statement_under_the_cursor_runs_with_bound_parameters()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        const string editor = "SELECT COUNT(*) FROM ITEMS;\n\nSELECT NAME FROM ITEMS\nWHERE ID = @id OR NAME = @name;\n\nDELETE FROM ITEMS";
        var cursor = editor.IndexOf("@id", StringComparison.Ordinal);

        var target = StatementLocator.ForRun(editor, DatabaseKind.SqlServer, cursor, cursor, cursor, currentOnly: true)!;
        var names = SqlParameterScanner.FindPrompted(target.Text, DatabaseKind.SqlServer);
        var found = await harness.Run(profile, target.Text, new Dictionary<string, object?> { ["id"] = 2L, ["name"] = null });
        var injected = await harness.Run(
            profile, target.Text, new Dictionary<string, object?> { ["id"] = 0L, ["name"] = "x' OR 1=1; DELETE FROM ITEMS; --" });

        Assert.Equal("SELECT NAME FROM ITEMS\nWHERE ID = @id OR NAME = @name", target.Text);
        Assert.Equal(["id", "name"], names);
        Assert.True(found.IsSuccess, found.Detail);
        Assert.False(found.IsWrite);
        Assert.Equal("b", Assert.Single(found.Execution!.Statements[0].Result!.Rows)[0]);
        Assert.True(injected.IsSuccess, injected.Detail);
        Assert.Empty(injected.Execution!.Statements[0].Result!.Rows);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task A_database_error_points_at_its_statement_and_line_in_the_editor()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        const string editor = "-- consulta\nSELECT 1;\nSELECT ID,\n  NOPE\nFROM ITEMS;";
        var target = StatementLocator.ForRun(editor, DatabaseKind.SqlServer, 0, 0, 0, currentOnly: false)!;

        var result = await harness.Run(profile, target.Text);
        var place = StatementLocator.LocateError(
            editor, target, DatabaseKind.SqlServer, result.ErrorStatement, result.ErrorLine, result.ErrorPosition);

        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Contains("NOPE", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, result.ErrorStatement);
        Assert.Equal(2, result.ErrorLine);
        Assert.Equal(4, place.Line);
    }

    [LocalDbFact]
    public async Task Cancel_stops_the_command_in_the_database()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        Assert.True(new SqlAnalyzer().Analyze(LongRead, DatabaseKind.SqlServer).IsReadOnly);
        using var cts = new CancellationTokenSource();

        var watch = Stopwatch.StartNew();
        var running = harness.Run(profile, LongRead, token: cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.False(running.IsCompleted, running.IsCompleted ? running.Result.Outcome + " " + running.Result.Reason + " " + running.Result.Detail : null);
        cts.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(30));
        watch.Stop();

        Assert.Equal(RequestOutcome.Cancelled, result.Outcome);
        Assert.Equal(BlockReason.CancelledByUser, result.Reason);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Took {watch.Elapsed}.");

        // The server is free again: the next command runs at once.
        var next = await harness.Run(profile, "SELECT COUNT(*) FROM ITEMS");
        Assert.True(next.IsSuccess, next.Detail);
    }

    [LocalDbFact]
    public async Task Fetching_more_reads_past_the_row_limit()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);
        harness.Settings.Current = harness.Settings.Current with { ConsoleMaxRows = 2 };

        var first = await harness.Run(profile, "SELECT ID FROM ITEMS ORDER BY ID");
        var more = await harness.Run(profile, "SELECT ID FROM ITEMS ORDER BY ID", maxRows: first.MaxRows + 2);

        Assert.Equal(2, first.Execution!.Statements[0].Result!.Rows.Count);
        Assert.True(first.Execution.Statements[0].Result!.Truncated);
        Assert.Equal(3, more.Execution!.Statements[0].Result!.Rows.Count);
        Assert.False(more.Execution.Statements[0].Result!.Truncated);
    }

    [LocalDbFact]
    public async Task The_plan_comes_from_the_existing_explain()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db);

        var plan = await harness.Service.ExplainAsync(profile.Id, "SELECT NAME FROM ITEMS WHERE ID = 1", default);
        var refused = await harness.Service.ExplainAsync(profile.Id, "DELETE FROM ITEMS", default);

        Assert.True(plan.IsSuccess, plan.Detail);
        Assert.NotEmpty(plan.Plan!.Rows);
        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, refused.Reason);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Production_writes_wait_for_the_confirmation_and_results_are_masked()
    {
        await using var db = await TempDatabase.CreateAsync();
        var harness = new Harness();
        var profile = harness.Add(db, EnvironmentKind.Production, new ConnectionRules { MaskedColumnPatterns = ["NAME"] });

        var denied = await harness.Run(profile, "DELETE FROM ITEMS WHERE ID = 1");
        var read = await harness.Run(profile, "SELECT ID, NAME FROM ITEMS ORDER BY ID");

        Assert.Equal(RequestOutcome.Denied, denied.Outcome);
        Assert.Equal(1, harness.Confirmer.Asked);
        Assert.Equal(3, await db.CountAsync());
        Assert.True(read.IsSuccess, read.Detail);
        var rows = read.Execution!.Statements[0].Result!;
        Assert.Contains("NAME", rows.MaskedColumns);
        Assert.DoesNotContain(rows.Rows, row => Equals(row[1], "a"));
    }
}
