namespace Doorman.Gateway;

using System.Data.Common;
using Doorman.Core;
using Microsoft.Extensions.Logging;

/// <summary>
/// Runs SQL typed by the owner in the Console page. It is never reached through MCP and does not follow the rules given
/// to the AIs (permissions, schemas, blocked tables, approvals, grants, pause, rate limit, "Ativa"): the password is the
/// owner's. Its own rules: the vault must be unlocked; a request that only reads (every statement a plain SELECT, as
/// classified by the analyzer of the connection's dialect) runs as the main user in a read-only transaction; anything
/// else, including statements the analyzer flagged but providers can run, is a write and runs in one transaction as the
/// write user when the connection has one; a write on a production connection runs only after
/// <see cref="IConsoleWriteConfirmer"/> said yes, and nothing runs otherwise. Results are masked like for the AIs
/// (column patterns and value kinds), except the columns the owner revealed. Limits come from the Console settings,
/// not from the connection. Every execution goes to the history with <see cref="RequestOrigin.Console"/>, the SQL and the
/// database error encrypted, never values. Public methods never throw, except <see cref="OperationCanceledException"/>
/// for a token cancelled before any work started. In the manual mode, writes go to a transaction that stays open (see
/// ConsoleService.Transactions.cs).
/// </summary>
public sealed partial class ConsoleService
{
    /// <summary>History tool name of a Console execution.</summary>
    public const string ExecuteTool = "console";

    /// <summary>History tool name of a column revealed in the Console.</summary>
    public const string RevealTool = "console_reveal";

    /// <summary>History tool name of a plan asked in the Console.</summary>
    public const string ExplainTool = "console_explain";

    /// <summary>Most rows per result set a request may ask for ("Buscar mais").</summary>
    public const int MaxRowsCeiling = 1_000_000;

    // Keys of Exception.Data written by the providers (Doorman.Providers.DatabaseErrorData) on a database error.
    private const string ErrorStatementKey = "Doorman.StatementIndex";
    private const string ErrorLineKey = "Doorman.ErrorLine";
    private const string ErrorPositionKey = "Doorman.ErrorPosition";

    /// <summary>Seconds added on top of the Console timeout before the call is cancelled.</summary>
    private const int CancelGraceSeconds = 5;

    private readonly IVault _vault;
    private readonly IConnectionRepository _connections;
    private readonly ISqlAnalyzer _analyzer;
    private readonly IDatabaseProviderFactory _providers;
    private readonly IHistoryRepository _history;
    private readonly ISettingsStore _settings;
    private readonly IConsoleWriteConfirmer _confirmer;
    private readonly ConsoleServiceOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConsoleService> _logger;

    /// <summary>Creates the service with its collaborators.</summary>
    public ConsoleService(
        IVault vault,
        IConnectionRepository connections,
        ISqlAnalyzer analyzer,
        IDatabaseProviderFactory providers,
        IHistoryRepository history,
        ISettingsStore settings,
        IConsoleWriteConfirmer confirmer,
        ConsoleServiceOptions options,
        TimeProvider timeProvider,
        ILogger<ConsoleService> logger,
        IConsoleTransactionPrompt? transactionPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(confirmer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _vault = vault;
        _connections = connections;
        _analyzer = analyzer;
        _providers = providers;
        _history = history;
        _settings = settings;
        _confirmer = confirmer;
        _options = options;
        _clock = timeProvider;
        _logger = logger;
        _prompt = transactionPrompt;
        _vault.StateChanged += OnVaultStateChanged;
    }

    /// <summary>The client every Console request is recorded under.</summary>
    private ClientContext Client => new() { Name = _options.ClientName };

    /// <summary>True when <paramref name="sql"/> would run as a write on <paramref name="kind"/> (see the class remarks).</summary>
    public bool IsWrite(string sql, DatabaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return !_analyzer.Analyze(sql, kind).IsReadOnly;
    }

    /// <summary>Runs the request. See the class remarks for the rules.</summary>
    public async Task<ConsoleResult> ExecuteAsync(ConsoleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var trace = NewTrace(ExecuteTool);
        trace.Sql = request.Sql;
        var isWrite = false;
        try
        {
            if (_vault.State != VaultState.Unlocked)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.VaultLocked, isWrite);
            }

            var profile = _connections.GetById(request.ConnectionId);
            if (profile is null)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.UnknownConnection, isWrite);
            }

            trace.UseConnection(profile);

            var analysis = _analyzer.Analyze(request.Sql, profile.Kind);
            trace.SetStatements(analysis);

            // Providers run only statements they understand: nothing to run, or a kind they never execute, is refused here.
            if (analysis.Statements.Count == 0)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.ParseError, isWrite, analysis.Error);
            }

            var forbidden = analysis.Statements.FirstOrDefault(statement =>
                statement.Kind is StatementKind.TransactionControl or StatementKind.Other);
            if (forbidden is not null)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.StatementNotAllowed, isWrite, forbidden.Kind.ToString());
            }

            // Only what the analyzer is sure is a plain read is a read; anything else, even what it flagged, is a write.
            var readOnly = analysis.IsReadOnly;
            isWrite = !readOnly;

            var (route, refusal) = RouteFor(profile, request.Manual, readOnly);
            if (refusal != ConsoleTransactionNote.None)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.StatementNotAllowed, isWrite, note: refusal);
            }

            var commitsByItself = route is not null && CommitsByItself(profile, analysis.Statements);
            if (commitsByItself && analysis.Statements.Any(statement => statement.Kind != StatementKind.Ddl))
            {
                // Mixed with other statements, part would be committed and part pending.
                return Fail(trace, RequestOutcome.Blocked, BlockReason.DdlMustBeAlone, isWrite);
            }

            if (isWrite && profile.Environment == EnvironmentKind.Production)
            {
                var confirmation = new ConsoleWriteConfirmation
                {
                    ConnectionName = profile.Name,
                    Environment = profile.Environment,
                    Sql = request.Sql,
                    Operations = analysis.Statements.Select(statement => statement.Kind).Distinct().ToArray(),
                };
                if (!await _confirmer.ConfirmWriteAsync(confirmation, cancellationToken).ConfigureAwait(false))
                {
                    return Fail(trace, RequestOutcome.Denied, BlockReason.ApprovalDenied, isWrite);
                }
            }

            if (commitsByItself)
            {
                // The engine would commit what is pending anyway: the owner agrees first, then it is an explicit commit and the
                // DDL runs on its own, so the state is always known.
                if (route!.Joined is { } pending && !await CommitForDdlAsync(pending, cancellationToken).ConfigureAwait(false))
                {
                    return Fail(trace, RequestOutcome.Denied, BlockReason.ApprovalDenied, isWrite);
                }

                route = null;
            }

            var settings = _settings.Load();
            var timeoutSeconds = Math.Max(1, settings.ConsoleTimeoutSeconds);
            var maxRows = request.MaxRows is { } asked
                ? Math.Clamp(asked, 1, MaxRowsCeiling)
                : Math.Clamp(settings.ConsoleMaxRows, 1, MaxRowsCeiling);
            var execution = new ExecutionRequest
            {
                Statements = analysis.Statements,
                ReadOnly = readOnly,
                MaxRows = maxRows,
                TimeoutSeconds = timeoutSeconds,
                Parameters = request.Parameters,

                // The owner's own writes have no affected-rows limit; production writes were confirmed above.
                MaxAffectedRows = int.MaxValue,
            };

            ExecutionResult? result;
            Denial? failure;
            ErrorPlace place;
            var note = ConsoleTransactionNote.None;
            if (route is null)
            {
                (result, failure, place) = await RunAsync(
                    profile,
                    ConnectionCredentials.For(profile, readOnly),
                    timeoutSeconds,
                    (provider, target, password, token) => provider.ExecuteAsync(target, password, execution, token),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var ran = await RunInTransactionAsync(profile, route, execution, accept: null, cancellationToken).ConfigureAwait(false);
                (result, failure, place, note) = (ran.Run?.Result, ran.Failure, ran.Place, ran.Note);
            }

            if (failure is not null || result is null)
            {
                return Failed(trace, failure, place, isWrite) with { InTransaction = route?.Joined is not null || note == ConsoleTransactionNote.Ended, Transaction = note };
            }

            if (route is null)
            {
                NoteStructure(profile.Id, analysis.Statements);
            }

            var masked = Mask(profile, result, request.RevealedColumns);
            trace.RowCount = masked.Statements.Sum(statement => statement.Result?.Rows.Count ?? 0);
            var affected = masked.Statements.Where(statement => statement.AffectedRows is not null)
                .Select(statement => statement.AffectedRows!.Value)
                .ToArray();
            trace.AffectedRows = affected.Length > 0 ? affected.Sum() : null;
            trace.Complete(RequestOutcome.Executed);
            return new ConsoleResult { Outcome = RequestOutcome.Executed, Execution = masked, IsWrite = isWrite, MaxRows = maxRows, InTransaction = route is not null, Transaction = note };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(trace, RequestOutcome.Cancelled, BlockReason.CancelledByUser, isWrite);
        }
        catch (Exception ex)
        {
            // Only the type is logged: exception messages may echo database content.
            _logger.LogError("Unexpected {ExceptionType} in the Console.", ex.GetType().FullName);
            return Fail(trace, RequestOutcome.Failed, BlockReason.DatabaseError, isWrite);
        }
    }

    /// <summary>
    /// The plan of one plain read (the existing explain of the providers), run as the main user with the Console timeout.
    /// Anything else (a write, several statements, nothing to plan) is refused before reaching the database. Recorded in the
    /// history like an execution, without values. Never throws, except for a token cancelled before any work started.
    /// </summary>
    public async Task<ConsoleResult> ExplainAsync(Guid connectionId, string sql, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sql);
        cancellationToken.ThrowIfCancellationRequested();

        var trace = NewTrace(ExplainTool);
        trace.Sql = sql;
        try
        {
            if (_vault.State != VaultState.Unlocked)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.VaultLocked, isWrite: false);
            }

            var profile = _connections.GetById(connectionId);
            if (profile is null)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.UnknownConnection, isWrite: false);
            }

            trace.UseConnection(profile);
            var analysis = _analyzer.Analyze(sql, profile.Kind);
            trace.SetStatements(analysis);
            if (analysis.Statements.Count == 0)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.ParseError, isWrite: false, analysis.Error);
            }

            if (analysis.Statements.Count != 1 || !analysis.IsReadOnly)
            {
                return Fail(trace, RequestOutcome.Blocked, BlockReason.RunQueryRequiresSingleSelect, isWrite: !analysis.IsReadOnly);
            }

            if (StructureChangedIn(profile.Id))
            {
                return Fail(
                    trace, RequestOutcome.Blocked, BlockReason.StatementNotAllowed, isWrite: false, note: ConsoleTransactionNote.StructureChanged);
            }

            var statement = analysis.Statements[0];
            var timeoutSeconds = Math.Max(1, _settings.Load().ConsoleTimeoutSeconds);
            var (plan, failure, place) = await RunAsync(
                profile,
                ConnectionCredentials.ForReads(profile),
                timeoutSeconds,
                (provider, target, password, token) => provider.ExplainAsync(target, password, statement, timeoutSeconds, token),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null || plan is null)
            {
                return Failed(trace, failure, place, isWrite: false);
            }

            trace.RowCount = plan.Rows.Count;
            trace.Complete(RequestOutcome.Executed);
            return new ConsoleResult { Outcome = RequestOutcome.Executed, Plan = plan };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(trace, RequestOutcome.Cancelled, BlockReason.CancelledByUser, isWrite: false);
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} in the Console plan.", ex.GetType().FullName);
            return Fail(trace, RequestOutcome.Failed, BlockReason.DatabaseError, isWrite: false);
        }
    }

    /// <summary>
    /// Records that the owner revealed <paramref name="column"/> of a result on the connection: only the column name, never
    /// a value. False when the vault is locked or the connection does not exist (nothing is recorded then).
    /// </summary>
    public bool RecordReveal(Guid connectionId, string column)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        if (_vault.State != VaultState.Unlocked || _connections.GetById(connectionId) is not { } profile)
        {
            return false;
        }

        var trace = NewTrace(RevealTool);
        trace.UseConnection(profile);
        trace.Complete(RequestOutcome.Executed, detail: column);
        return true;
    }

    private RequestTrace NewTrace(string tool) =>
        new(tool, Client, _clock, _history, _vault, _logger) { Origin = RequestOrigin.Console };

    /// <summary>
    /// Calls the provider as <paramref name="target"/> (the profile with the credentials chosen for the request), whose
    /// password is decrypted only now. The caller's token cancels the command in the database (the providers call
    /// <see cref="DbCommand.Cancel"/>); so does the Console timeout, a few seconds after the command's own.
    /// </summary>
    private async Task<(T? Value, Denial? Failure, ErrorPlace Place)> RunAsync<T>(
        ConnectionProfile profile,
        ConnectionProfile target,
        int timeoutSeconds,
        Func<IDatabaseProvider, ConnectionProfile, string?, CancellationToken, Task<T>> call,
        CancellationToken callerToken)
        where T : class
    {
        var password = target.UseWallet || target.EncryptedPassword is null ? null : _vault.Decrypt(target.EncryptedPassword);
        var provider = _providers.Get(profile.Kind);
        return await GuardAsync(profile, timeoutSeconds, token => call(provider, target, password, token), callerToken).ConfigureAwait(false);
    }

    /// <summary>Runs a provider call with the Console timeout and turns its exceptions into what the page and the history show.</summary>
    private async Task<(T? Value, Denial? Failure, ErrorPlace Place)> GuardAsync<T>(
        ConnectionProfile profile, int timeoutSeconds, Func<CancellationToken, Task<T>> call, CancellationToken callerToken)
        where T : class
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds + CancelGraceSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeout.Token);
        try
        {
            return (await call(linked.Token).ConfigureAwait(false), null, default);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return (default, new Denial(
                RequestOutcome.Failed, BlockReason.Timeout, GatewayMessages.Timeout(profile.Name, timeoutSeconds), "Timeout"), default);
        }
        catch (OperationCanceledException)
        {
            return (default, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled), default);
        }
        catch (AffectedRowsLimitExceededException ex)
        {
            // Not expected (no limit is set), kept so a provider change cannot turn it into an internal error.
            return (default, new Denial(
                RequestOutcome.Blocked,
                BlockReason.AffectedRowsLimitExceeded,
                GatewayMessages.AffectedRowsLimitExceeded(profile.Name, ex.Actual, ex.Limit)), default);
        }
        catch (DbException) when (callerToken.IsCancellationRequested)
        {
            // A cancelled command often ends with the driver's own error ("operation cancelled by user"): it was the owner.
            return (default, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled), default);
        }
        catch (DbException ex)
        {
            return (default, new Denial(
                RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.DatabaseError(profile.Name, ex.Message), DatabaseMessage: ex.Message),
                ErrorPlace.From(ex));
        }
    }

    /// <summary>Ends a request the provider did not complete, with what the page shows about the failure.</summary>
    private static ConsoleResult Failed(RequestTrace trace, Denial? failure, ErrorPlace place, bool isWrite)
    {
        var denial = failure ?? new Denial(RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected);
        trace.Complete(denial.Outcome, denial.Reason, denial.Detail, denial.DatabaseMessage);
        return new ConsoleResult
        {
            Outcome = denial.Outcome,
            Reason = denial.Reason,
            Detail = denial.DatabaseMessage ?? denial.Detail,
            IsWrite = isWrite,
            ErrorStatement = place.Statement,
            ErrorLine = place.Line,
            ErrorPosition = place.Position,
        };
    }

    /// <summary>Where a database error happened, as the provider wrote it into the exception.</summary>
    private readonly record struct ErrorPlace(int? Statement, int? Line, int? Position)
    {
        public static ErrorPlace From(DbException exception) =>
            new(Read(exception, ErrorStatementKey), Read(exception, ErrorLineKey), Read(exception, ErrorPositionKey));

        private static int? Read(Exception exception, string key) => exception.Data[key] is int value ? value : null;
    }

    private static ExecutionResult Mask(ConnectionProfile profile, ExecutionResult execution, IReadOnlyCollection<string> revealed)
    {
        var revealedSet = revealed.Count == 0 ? null : new HashSet<string>(revealed, StringComparer.OrdinalIgnoreCase);
        var rules = profile.Rules;
        return execution with
        {
            Statements = execution.Statements
                .Select(statement => statement with
                {
                    Result = statement.Result is null
                        ? null
                        : ColumnMasker.Apply(statement.Result, rules.MaskedColumnPatterns, rules.MaskedValueKinds, revealedSet),

                    // Samples are for the AI approval only; the Console never asks for one.
                    Sample = null,
                })
                .ToArray(),
        };
    }

    /// <summary>
    /// Ends the request. <paramref name="shownDetail"/> goes to the page only: like for AI requests, the history keeps no
    /// analyzer message (it may quote the SQL).
    /// </summary>
    private static ConsoleResult Fail(
        RequestTrace trace,
        RequestOutcome outcome,
        BlockReason reason,
        bool isWrite,
        string? shownDetail = null,
        ConsoleTransactionNote note = ConsoleTransactionNote.None)
    {
        trace.Complete(outcome, reason);
        return new ConsoleResult { Outcome = outcome, Reason = reason, Detail = shownDetail, IsWrite = isWrite, Transaction = note };
    }
}
