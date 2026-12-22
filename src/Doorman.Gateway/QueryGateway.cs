namespace Doorman.Gateway;

using System.Diagnostics.CodeAnalysis;
using Doorman.Core;
using Microsoft.Extensions.Logging;

/// <summary>
/// The policy engine every MCP tool goes through (docs/PLAN.md sections 6 to 8). Steps are checked in
/// order and the first failure ends the request. Public methods never throw, except
/// <see cref="OperationCanceledException"/> for a token cancelled before any work started.
/// </summary>
public sealed partial class QueryGateway : IQueryGateway
{
    /// <summary>MCP tool name for list_connections.</summary>
    internal const string ListConnectionsTool = "list_connections";

    /// <summary>MCP tool name for list_tables.</summary>
    internal const string ListTablesTool = "list_tables";

    /// <summary>MCP tool name for describe_table.</summary>
    internal const string DescribeTableTool = "describe_table";

    /// <summary>MCP tool name for run_query.</summary>
    internal const string RunQueryTool = "run_query";

    /// <summary>MCP tool name for execute_sql.</summary>
    internal const string ExecuteSqlTool = "execute_sql";

    /// <summary>MCP tool name for explain_query.</summary>
    internal const string ExplainQueryTool = "explain_query";

    /// <summary>Maximum tables returned by list_tables.</summary>
    internal const int MaxListedTables = 500;

    private const int PreviewLength = 200;

    /// <summary>Seconds added on top of the connection timeout before the gateway cancels a query.</summary>
    private const int CancelGraceSeconds = 5;

    private readonly IVault _vault;
    private readonly IGatewayControl _control;
    private readonly IConnectionRepository _connections;
    private readonly ISqlAnalyzer _analyzer;
    private readonly IDatabaseProviderFactory _providers;
    private readonly IApprovalBroker _approvals;
    private readonly IActivityMonitor _activity;
    private readonly IHistoryRepository _history;
    private readonly ISavedQueryRepository _savedQueries;
    private readonly ISettingsStore _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<QueryGateway> _logger;
    private readonly RateLimiter _rateLimiter;

    /// <summary>Creates the gateway with its collaborators.</summary>
    public QueryGateway(
        IVault vault,
        IGatewayControl control,
        IConnectionRepository connections,
        ISqlAnalyzer analyzer,
        IDatabaseProviderFactory providers,
        IApprovalBroker approvals,
        IActivityMonitor activity,
        IHistoryRepository history,
        ISavedQueryRepository savedQueries,
        ISettingsStore settings,
        TimeProvider timeProvider,
        ILogger<QueryGateway> logger)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(approvals);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(savedQueries);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _vault = vault;
        _control = control;
        _connections = connections;
        _analyzer = analyzer;
        _providers = providers;
        _approvals = approvals;
        _activity = activity;
        _history = history;
        _savedQueries = savedQueries;
        _settings = settings;
        _clock = timeProvider;
        _logger = logger;
        _rateLimiter = new RateLimiter(timeProvider);
    }

    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<ConnectionSummary>>> ListConnectionsAsync(
        ClientContext client, CancellationToken cancellationToken) =>
        RunToolAsync<IReadOnlyList<ConnectionSummary>>(ListConnectionsTool, client, cancellationToken, trace =>
        {
            var denial = CheckVaultAndControl();
            if (denial is not null)
            {
                return Task.FromResult(Fail<IReadOnlyList<ConnectionSummary>>(trace, denial));
            }

            var now = _clock.GetUtcNow();
            var summaries = _connections.GetAll()
                .Where(profile => profile.IsActiveAt(now) && client.MayUse(profile.Id))
                .OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .Select(profile => ToSummary(profile, client))
                .ToArray();

            return Task.FromResult(Succeed<IReadOnlyList<ConnectionSummary>>(trace, summaries, summaries.Length, null));
        });

    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<TableInfo>>> ListTablesAsync(
        ClientContext client, string connection, string? schema, string? nameFilter, CancellationToken cancellationToken) =>
        RunToolAsync<IReadOnlyList<TableInfo>>(ListTablesTool, client, cancellationToken, async trace =>
        {
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<IReadOnlyList<TableInfo>>(trace, denial ?? InternalFailure());
            }

            var reader = ConnectionCredentials.ForReads(profile);
            var password = DecryptPassword(reader);
            var provider = _providers.Get(profile.Kind);
            var (tables, failure) = await RunMetadataAsync(
                profile,
                ct => provider.ListTablesAsync(reader, password, schema, nameFilter, MaxListedTables, ct),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return Fail<IReadOnlyList<TableInfo>>(trace, failure);
            }

            var visible = (tables ?? Array.Empty<TableInfo>())
                .Where(table => ObjectRules.Check(profile.Rules, QualifiedName(table)) is null)
                .Take(MaxListedTables)
                .ToArray();

            return Succeed<IReadOnlyList<TableInfo>>(trace, visible, visible.Length, null);
        });

    /// <inheritdoc />
    public Task<GatewayResult<TableDescription>> DescribeTableAsync(
        ClientContext client, string connection, string table, CancellationToken cancellationToken) =>
        RunToolAsync<TableDescription>(DescribeTableTool, client, cancellationToken, async trace =>
        {
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<TableDescription>(trace, denial ?? InternalFailure());
            }

            var preCheck = ObjectRules.CheckBeforeLookup(profile.Rules, table);
            if (preCheck is not null)
            {
                return Fail<TableDescription>(trace, BlockedObjectDenial(profile.Name, table, preCheck.Value, table));
            }

            var reader = ConnectionCredentials.ForReads(profile);
            var password = DecryptPassword(reader);
            var provider = _providers.Get(profile.Kind);
            var (description, failure) = await RunMetadataAsync(
                profile,
                ct => provider.DescribeTableAsync(reader, password, table, ct),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return Fail<TableDescription>(trace, failure);
            }

            if (description is null)
            {
                return Fail<TableDescription>(trace, new Denial(
                    RequestOutcome.Failed,
                    BlockReason.DatabaseError,
                    GatewayMessages.TableNotFound(table)));
            }

            // The name written by the AI may omit the schema; the check uses the schema the database returned.
            var resolvedName = QualifiedName(description.Schema, description.Name);
            var postCheck = ObjectRules.Check(profile.Rules, resolvedName);
            if (postCheck is not null)
            {
                return Fail<TableDescription>(trace, BlockedObjectDenial(profile.Name, resolvedName, postCheck.Value, resolvedName));
            }

            return Succeed<TableDescription>(trace, description, null, null);
        });

    /// <inheritdoc />
    public Task<GatewayResult<QueryResult>> RunQueryAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken) =>
        RunToolAsync<QueryResult>(RunQueryTool, client, cancellationToken, async trace =>
        {
            trace.Sql = sql;
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<QueryResult>(trace, denial ?? InternalFailure());
            }

            var analysis = _analyzer.Analyze(sql, profile.Kind);
            trace.SetStatements(analysis);

            denial = CheckStatements(profile, client, analysis, GatewayMessages.RunQuerySingleSelect);
            if (denial is not null)
            {
                return Fail<QueryResult>(trace, denial);
            }

            denial = await RequestApprovalAsync(trace, client, profile, analysis, cancellationToken).ConfigureAwait(false);
            if (denial is not null)
            {
                return Fail<QueryResult>(trace, denial);
            }

            var (execution, failure) = await ExecuteAsync(trace, profile, analysis, maxRows, cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null || execution is null)
            {
                return Fail<QueryResult>(trace, failure ?? new Denial(
                    RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected));
            }

            var single = execution.Statements.FirstOrDefault()?.Result ?? new QueryResult();
            var masked = ColumnMasker.Apply(single, profile.Rules.MaskedColumnPatterns, profile.Rules.MaskedValueKinds);
            return Succeed(trace, masked, masked.Rows.Count, null);
        });

    /// <inheritdoc />
    public Task<GatewayResult<ExecutionResult>> ExecuteSqlAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken) =>
        RunToolAsync<ExecutionResult>(ExecuteSqlTool, client, cancellationToken, async trace =>
        {
            trace.Sql = sql;
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<ExecutionResult>(trace, denial ?? InternalFailure());
            }

            var analysis = _analyzer.Analyze(sql, profile.Kind);
            trace.SetStatements(analysis);

            denial = CheckStatements(profile, client, analysis, singleSelectMessage: null);
            if (denial is not null)
            {
                return Fail<ExecutionResult>(trace, denial);
            }

            var (execution, failure) = await ApproveAndExecuteAsync(
                trace, client, profile, analysis, maxRows, cancellationToken).ConfigureAwait(false);
            if (failure is not null || execution is null)
            {
                return Fail<ExecutionResult>(trace, failure ?? new Denial(
                    RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected));
            }

            return SucceedWithExecution(trace, profile, execution);
        });

    /// <inheritdoc />
    public Task<GatewayResult<QueryResult>> ExplainQueryAsync(
        ClientContext client, string connection, string sql, CancellationToken cancellationToken) =>
        RunToolAsync<QueryResult>(ExplainQueryTool, client, cancellationToken, async trace =>
        {
            trace.Sql = sql;
            var denial = CheckConnection(trace, client, connection, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<QueryResult>(trace, denial ?? InternalFailure());
            }

            var analysis = _analyzer.Analyze(sql, profile.Kind);
            trace.SetStatements(analysis);

            denial = CheckStatements(profile, client, analysis, GatewayMessages.ExplainQuerySingleSelect);
            if (denial is not null)
            {
                return Fail<QueryResult>(trace, denial);
            }

            // No approval step: the statement is never run, only planned. This holds even with RequireApprovalForReads.
            var (plan, failure) = await ExplainAsync(trace, profile, analysis.Statements[0], cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null || plan is null)
            {
                return Fail<QueryResult>(trace, failure ?? InternalFailure());
            }

            return Succeed(trace, plan, plan.Rows.Count, null);
        });

    /// <summary>Masks the result sets of an execution and completes the trace with its row and affected-row counts.</summary>
    private GatewayResult<ExecutionResult> SucceedWithExecution(
        RequestTrace trace, ConnectionProfile profile, ExecutionResult execution)
    {
        var masked = execution with
        {
            Statements = execution.Statements
                .Select(statement => statement.Result is null
                    ? statement
                    : statement with
                    {
                        Result = ColumnMasker.Apply(statement.Result, profile.Rules.MaskedColumnPatterns, profile.Rules.MaskedValueKinds),
                    })
                .ToArray(),
        };

        var rowCount = masked.Statements.Sum(statement => statement.Result?.Rows.Count ?? 0);
        var affected = masked.Statements.Where(statement => statement.AffectedRows is not null)
            .Select(statement => statement.AffectedRows!.Value)
            .ToArray();
        return Succeed(trace, masked, rowCount, affected.Length > 0 ? affected.Sum() : null);
    }

    /// <summary>
    /// Runs one tool call: creates its history trace and converts any unexpected exception into a
    /// generic failure. The body must complete the trace through <see cref="Succeed{T}"/> or <see cref="Fail{T}"/>.
    /// </summary>
    private async Task<GatewayResult<T>> RunToolAsync<T>(
        string tool,
        ClientContext client,
        CancellationToken cancellationToken,
        Func<RequestTrace, Task<GatewayResult<T>>> body)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var trace = new RequestTrace(tool, client, _clock, _history, _vault, _logger);
        try
        {
            return await body(trace).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail<T>(trace, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled));
        }
        catch (Exception ex)
        {
            // Only the type is logged: exception messages and stack data may echo database content.
            _logger.LogError("Unexpected {ExceptionType} while handling {Tool}.", ex.GetType().FullName, tool);
            return Fail<T>(trace, new Denial(RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected));
        }
    }

    /// <summary>Steps 1 and 2: vault and global pause.</summary>
    private static Denial InternalFailure() =>
        new(RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected);

    private Denial? CheckVaultAndControl()
    {
        if (_vault.State != VaultState.Unlocked)
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.VaultLocked, GatewayMessages.VaultLocked);
        }

        if (_control.IsPaused)
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.Paused, GatewayMessages.Paused);
        }

        return null;
    }

    /// <summary>Steps 1 to 6: vault, pause, connection exists, enabled, client allowed, rate limit.</summary>
    private Denial? CheckConnection(
        RequestTrace trace,
        ClientContext client,
        string connectionName,
        [NotNullWhen(false)] out ConnectionProfile? profile)
    {
        profile = null;

        var denial = CheckVaultAndControl();
        if (denial is not null)
        {
            return denial;
        }

        var found = _connections.GetByName(connectionName);
        if (found is null)
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.UnknownConnection, GatewayMessages.UnknownConnection(connectionName));
        }

        trace.UseConnection(found);

        if (!found.IsActiveAt(_clock.GetUtcNow()))
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.ConnectionDisabled, GatewayMessages.ConnectionDisabled(found.Name));
        }

        if (!client.MayUse(found.Id))
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.ClientNotAllowed, GatewayMessages.ClientNotAllowed(found.Name));
        }

        if (!_rateLimiter.TryAcquire(found.Id, found.Rules.MaxRequestsPerMinute))
        {
            return new Denial(
                RequestOutcome.Blocked,
                BlockReason.RateLimited,
                GatewayMessages.RateLimited(found.Name, found.Rules.MaxRequestsPerMinute));
        }

        profile = found;
        return null;
    }

    /// <summary>Steps 7 to 11: analysis result, single-SELECT shape (run_query, explain_query), schema and table rules, DDL alone, permissions.</summary>
    private static Denial? CheckStatements(ConnectionProfile profile, ClientContext client, SqlAnalysis analysis, string? singleSelectMessage)
    {
        if (!analysis.IsValid)
        {
            return new Denial(
                RequestOutcome.Blocked,
                analysis.ErrorReason ?? BlockReason.ParseError,
                GatewayMessages.ParseError(analysis.Error));
        }

        if (analysis.Statements.Count == 0)
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.ParseError, GatewayMessages.NoStatement);
        }

        var forbidden = analysis.Statements.FirstOrDefault(statement =>
            statement.Kind is StatementKind.TransactionControl or StatementKind.Other);
        if (forbidden is not null)
        {
            return new Denial(
                RequestOutcome.Blocked,
                BlockReason.StatementNotAllowed,
                GatewayMessages.StatementNotAllowed(forbidden.Kind));
        }

        if (singleSelectMessage is not null && !(analysis.Statements.Count == 1 && analysis.Statements[0].IsRead))
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.RunQueryRequiresSingleSelect, singleSelectMessage);
        }

        if (client.ReadOnly && !analysis.IsReadOnly)
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.ClientReadOnly, GatewayMessages.ClientReadOnly);
        }

        foreach (var statement in analysis.Statements)
        {
            foreach (var objectName in statement.ReferencedObjects)
            {
                var reason = ObjectRules.Check(profile.Rules, objectName);
                if (reason is not null)
                {
                    return BlockedNameDenial(profile, objectName, reason.Value);
                }
            }
        }

        if (analysis.Statements.Count > 1 && analysis.Statements.Any(statement => statement.Kind == StatementKind.Ddl))
        {
            return new Denial(RequestOutcome.Blocked, BlockReason.DdlMustBeAlone, GatewayMessages.DdlMustBeAlone);
        }

        foreach (var permission in analysis.RequiredPermissions.OrderBy(permission => permission))
        {
            if (!profile.Permissions.Get(permission).IsAllowed)
            {
                return new Denial(
                    RequestOutcome.Blocked,
                    BlockReason.PermissionDenied,
                    GatewayMessages.PermissionDenied(profile.Name, permission),
                    permission.ToString());
            }
        }

        return null;
    }

    /// <summary>
    /// Steps 12 and 13 of execute_sql. Without approval: run. With approval: normally ask first and run after;
    /// with a write preview (see <see cref="UsesPreview"/>): run in an open transaction, ask with the affected rows,
    /// then commit or roll back. A waived approval waives the row limit of reads as well, since all it could do is ask.
    /// </summary>
    private async Task<(ExecutionResult? Value, Denial? Failure)> ApproveAndExecuteAsync(
        RequestTrace trace,
        ClientContext client,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? maxRows,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? parameters = null,
        bool waiveApproval = false)
    {
        if (!waiveApproval)
        {
            if (UsesPreview(profile, analysis))
            {
                return await ExecuteWithPreviewAsync(
                    trace, client, profile, analysis, maxRows, cancellationToken, parameters).ConfigureAwait(false);
            }

            var denial = await RequestApprovalAsync(
                trace, client, profile, analysis, cancellationToken, parameters).ConfigureAwait(false);
            if (denial is not null)
            {
                return (default, denial);
            }
        }

        return await ExecuteAsync(trace, profile, analysis, maxRows, cancellationToken, parameters).ConfigureAwait(false);
    }

    /// <summary>Execute counts as a read too: a SELECT that calls code has that kind, and a procedure may return rows.</summary>
    private static bool NeedsApproval(ConnectionProfile profile, SqlAnalysis analysis) =>
        analysis.RequiredPermissions.Any(permission => profile.Permissions.Get(permission).RequiresApproval)
        || (profile.Rules.RequireApprovalForReads
            && analysis.Statements.Any(statement => statement.Kind is StatementKind.Select or StatementKind.Execute));

    /// <summary>
    /// The preview applies only when approval is needed, the connection opted in and every statement is
    /// INSERT, UPDATE, DELETE or MERGE. DDL, procedural blocks, EXEC, mixed batches and reads keep approval before running.
    /// </summary>
    private static bool UsesPreview(ConnectionProfile profile, SqlAnalysis analysis) =>
        profile.Rules.PreviewWritesBeforeApproval
        && !analysis.IsReadOnly
        && analysis.Statements.Count > 0
        && analysis.Statements.All(statement =>
            statement.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge)
        && NeedsApproval(profile, analysis);

    /// <summary>
    /// Step 12: approval when a required permission asks for it, when reads need approval or when the row estimate of
    /// a read-only request requires it (<see cref="CheckEstimateAsync"/>).
    /// The estimate comes first, so there is a single question and it shows the estimate.
    /// </summary>
    private async Task<Denial?> RequestApprovalAsync(
        RequestTrace trace,
        ClientContext client,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var (estimateRequiresApproval, failure) = await CheckEstimateAsync(
            trace, profile, analysis, parameters, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var needsApproval = NeedsApproval(profile, analysis);
        if (!estimateRequiresApproval && !needsApproval)
        {
            return null;
        }

        var onlyEstimateFailed = !needsApproval && trace.EstimatedRows is null;
        var decision = await AskApprovalAsync(
            trace, client, profile, analysis, onlyEstimateFailed, cancellationToken).ConfigureAwait(false);
        return decision switch
        {
            ApprovalDecision.Approved => null,
            ApprovalDecision.Denied => new Denial(RequestOutcome.Denied, BlockReason.ApprovalDenied, GatewayMessages.ApprovalDenied(profile.Name)),
            ApprovalDecision.Expired => new Denial(RequestOutcome.Denied, BlockReason.ApprovalExpired, GatewayMessages.ApprovalExpired(profile.Name)),
            _ => new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.ApprovalCancelled),
        };
    }

    /// <summary>
    /// Opens an approval request in the broker and waits for the answer (or its expiry, or the token). A request
    /// covered by an active grant is approved at once, without asking (<see cref="ApprovedByGrant"/>). The write
    /// preview builds its own request, with the affected rows, in <see cref="ExecuteWithPreviewAsync"/>.
    /// </summary>
    private Task<ApprovalDecision> AskApprovalAsync(
        RequestTrace trace,
        ClientContext client,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        bool estimateFailed,
        CancellationToken cancellationToken)
    {
        var request = NewApprovalRequest(trace, client, profile, analysis, previewAffectedRows: null) with
        {
            EstimateFailed = estimateFailed,
        };
        return ApprovedByGrant(trace, request)
            ? Task.FromResult(ApprovalDecision.Approved)
            : _approvals.RequestAsync(request, cancellationToken);
    }

    /// <summary>The approval request for the analysed statements, expiring after the configured approval timeout.</summary>
    private ApprovalRequest NewApprovalRequest(
        RequestTrace trace,
        ClientContext client,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? previewAffectedRows)
    {
        var now = _clock.GetUtcNow();
        var timeout = TimeSpan.FromSeconds(_settings.Load().ApprovalTimeoutSeconds);
        return new ApprovalRequest
        {
            RequestedAt = now,
            ExpiresAt = now + timeout,
            Client = client,
            ConnectionName = profile.Name,
            Environment = profile.Environment,
            Operations = analysis.Statements.Select(statement => statement.Kind).Distinct().ToArray(),
            Permissions = analysis.RequiredPermissions.OrderBy(permission => permission).ToArray(),
            Sql = trace.Sql ?? string.Empty,
            Statements = analysis.Statements,
            PreviewAffectedRows = previewAffectedRows,
            EstimatedRows = trace.EstimatedRows,
        };
    }

    /// <summary>
    /// Step 12 through a grant: true when an active grant covers <paramref name="request"/> (same client,
    /// connection, permissions and statement shapes, see <see cref="GrantScope"/>); the history then marks the
    /// request. Only the person's answer is skipped: every earlier step already ran and the limits still apply.
    /// </summary>
    private bool ApprovedByGrant(RequestTrace trace, ApprovalRequest request)
    {
        if (_approvals.FindGrant(request) is null)
        {
            return false;
        }

        trace.ViaGrant = true;
        return true;
    }

    private static Denial BlockedObjectDenial(string connection, string objectName, BlockReason reason, string detail) =>
        reason == BlockReason.SchemaNotAllowed
            ? new Denial(RequestOutcome.Blocked, reason, GatewayMessages.SchemaNotAllowed(connection, objectName), detail)
            : new Denial(RequestOutcome.Blocked, reason, GatewayMessages.TableBlocked(connection, objectName), detail);

    /// <summary>The denial for a name of a statement. One blocked only because a part is missing says which part to write.</summary>
    private static Denial BlockedNameDenial(ConnectionProfile profile, string objectName, BlockReason reason) =>
        reason == BlockReason.TableBlocked && ObjectRules.CheckBeforeLookup(profile.Rules, objectName) is null
            ? new Denial(RequestOutcome.Blocked, reason, GatewayMessages.TableMayBeBlocked(profile.Name, objectName), objectName)
            : BlockedObjectDenial(profile.Name, objectName, reason, objectName);

    private string? DecryptPassword(ConnectionProfile profile) =>
        profile.UseWallet || profile.EncryptedPassword is null ? null : _vault.Decrypt(profile.EncryptedPassword);

    private static ConnectionSummary ToSummary(ConnectionProfile profile, ClientContext client)
    {
        var allowed = new List<string> { "SELECT" };
        var approval = new List<string>();
        if (profile.Rules.RequireApprovalForReads)
        {
            approval.Add("SELECT");
        }

        // A read-only client never gets more than SELECT, whatever the connection allows.
        foreach (var permission in client.ReadOnly ? [] : profile.Permissions.Allowed)
        {
            allowed.Add(GatewayMessages.OperationName(permission));
            if (profile.Permissions.Get(permission).RequiresApproval)
            {
                approval.Add(GatewayMessages.OperationName(permission));
            }
        }

        return new ConnectionSummary
        {
            Name = profile.Name,
            Kind = profile.Kind,
            Environment = profile.Environment,
            Description = profile.Description,
            Instructions = profile.AiInstructions,
            MaxRows = profile.Rules.MaxRows,
            AllowedOperations = allowed,
            ApprovalRequired = approval,
        };
    }

    private static string QualifiedName(TableInfo table) => QualifiedName(table.Schema, table.Name);

    private static string QualifiedName(string schema, string name) =>
        string.IsNullOrEmpty(schema) ? name : $"{schema}.{name}";

    private static string Preview(string? sql) =>
        string.IsNullOrEmpty(sql) ? string.Empty : sql.Length <= PreviewLength ? sql : sql[..PreviewLength];

    private static int ClampMaxRows(int? requested, int configured) =>
        Math.Max(1, Math.Min(requested ?? configured, configured));

    private GatewayResult<T> Succeed<T>(RequestTrace trace, T value, int? rowCount, int? affectedRows)
    {
        trace.RowCount = rowCount;
        trace.AffectedRows = affectedRows;
        trace.Complete(RequestOutcome.Executed);
        return GatewayResult<T>.Success(value);
    }

    private static GatewayResult<T> Fail<T>(RequestTrace trace, Denial denial)
    {
        trace.Complete(denial.Outcome, denial.Reason, denial.Detail, denial.DatabaseMessage);
        return GatewayResult<T>.Failure(denial.Outcome, denial.Reason, denial.Message, denial.Detail);
    }
}
