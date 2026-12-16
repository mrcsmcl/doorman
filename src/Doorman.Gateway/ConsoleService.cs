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
/// for a token cancelled before any work started.
/// </summary>
public sealed class ConsoleService
{
    /// <summary>History tool name of a Console execution.</summary>
    public const string ExecuteTool = "console";

    /// <summary>History tool name of a column revealed in the Console.</summary>
    public const string RevealTool = "console_reveal";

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
        ILogger<ConsoleService> logger)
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

            var settings = _settings.Load();
            var timeoutSeconds = Math.Max(1, settings.ConsoleTimeoutSeconds);
            var execution = new ExecutionRequest
            {
                Statements = analysis.Statements,
                ReadOnly = readOnly,
                MaxRows = Math.Max(1, settings.ConsoleMaxRows),
                TimeoutSeconds = timeoutSeconds,

                // The owner's own writes have no affected-rows limit; production writes were confirmed above.
                MaxAffectedRows = int.MaxValue,
            };

            var (result, failure) = await RunAsync(profile, execution, timeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (failure is not null || result is null)
            {
                var denial = failure ?? new Denial(RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected);
                trace.Complete(denial.Outcome, denial.Reason, denial.Detail, denial.DatabaseMessage);
                return new ConsoleResult
                {
                    Outcome = denial.Outcome,
                    Reason = denial.Reason,
                    Detail = denial.DatabaseMessage ?? denial.Detail,
                    IsWrite = isWrite,
                };
            }

            var masked = Mask(profile, result, request.RevealedColumns);
            trace.RowCount = masked.Statements.Sum(statement => statement.Result?.Rows.Count ?? 0);
            var affected = masked.Statements.Where(statement => statement.AffectedRows is not null)
                .Select(statement => statement.AffectedRows!.Value)
                .ToArray();
            trace.AffectedRows = affected.Length > 0 ? affected.Sum() : null;
            trace.Complete(RequestOutcome.Executed);
            return new ConsoleResult { Outcome = RequestOutcome.Executed, Execution = masked, IsWrite = isWrite };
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

    /// <summary>Calls the provider with the credentials for the request; the password is decrypted only now.</summary>
    private async Task<(ExecutionResult? Value, Denial? Failure)> RunAsync(
        ConnectionProfile profile, ExecutionRequest request, int timeoutSeconds, CancellationToken callerToken)
    {
        var target = ConnectionCredentials.For(profile, request.ReadOnly);
        var password = target.UseWallet || target.EncryptedPassword is null ? null : _vault.Decrypt(target.EncryptedPassword);
        var provider = _providers.Get(profile.Kind);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds + CancelGraceSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeout.Token);
        try
        {
            return (await provider.ExecuteAsync(target, password, request, linked.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return (default, new Denial(
                RequestOutcome.Failed, BlockReason.Timeout, GatewayMessages.Timeout(profile.Name, timeoutSeconds), "Timeout"));
        }
        catch (OperationCanceledException)
        {
            return (default, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled));
        }
        catch (AffectedRowsLimitExceededException ex)
        {
            // Not expected (no limit is set), kept so a provider change cannot turn it into an internal error.
            return (default, new Denial(
                RequestOutcome.Blocked,
                BlockReason.AffectedRowsLimitExceeded,
                GatewayMessages.AffectedRowsLimitExceeded(profile.Name, ex.Actual, ex.Limit)));
        }
        catch (DbException ex)
        {
            return (default, new Denial(
                RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.DatabaseError(profile.Name, ex.Message), DatabaseMessage: ex.Message));
        }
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
        RequestTrace trace, RequestOutcome outcome, BlockReason reason, bool isWrite, string? shownDetail = null)
    {
        trace.Complete(outcome, reason);
        return new ConsoleResult { Outcome = outcome, Reason = reason, Detail = shownDetail, IsWrite = isWrite };
    }
}
