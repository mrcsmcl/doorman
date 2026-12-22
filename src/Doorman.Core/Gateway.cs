namespace Doorman.Core;

/// <summary>What the AI sees about a connection. Never host, user or password.</summary>
public sealed record ConnectionSummary
{
    public required string Name { get; init; }
    public DatabaseKind Kind { get; init; }
    public EnvironmentKind Environment { get; init; }
    public string Description { get; init; } = "";

    /// <summary>The connection's <see cref="ConnectionProfile.AiInstructions"/>.</summary>
    public string Instructions { get; init; } = "";

    public int MaxRows { get; init; }

    /// <summary>"SELECT" plus the allowed <see cref="SqlPermission"/> names in UPPER_SNAKE_CASE (e.g. "MULTIPLE_STATEMENTS").</summary>
    public IReadOnlyList<string> AllowedOperations { get; init; } = [];

    /// <summary>Same naming; operations that wait for the user's approval ("SELECT" when reads need approval).</summary>
    public IReadOnlyList<string> ApprovalRequired { get; init; } = [];
}

public sealed record GatewayResult<T>
{
    public RequestOutcome Outcome { get; init; }
    public T? Value { get; init; }
    public BlockReason? Reason { get; init; }

    /// <summary>Non-sensitive detail (permission name, table name...).</summary>
    public string? Detail { get; init; }

    /// <summary>English explanation addressed to the AI, saying what the user must enable in Doorman.</summary>
    public string? Message { get; init; }

    public bool IsSuccess => Outcome == RequestOutcome.Executed;

    public static GatewayResult<T> Success(T value) =>
        new() { Outcome = RequestOutcome.Executed, Value = value };

    public static GatewayResult<T> Failure(RequestOutcome outcome, BlockReason reason, string message, string? detail = null) =>
        new() { Outcome = outcome, Reason = reason, Message = message, Detail = detail };
}

/// <summary>The policy engine every MCP tool goes through (docs/PLAN.md section 8).</summary>
public interface IQueryGateway
{
    Task<GatewayResult<IReadOnlyList<ConnectionSummary>>> ListConnectionsAsync(
        ClientContext client, CancellationToken cancellationToken);

    Task<GatewayResult<IReadOnlyList<TableInfo>>> ListTablesAsync(
        ClientContext client, string connection, string? schema, string? nameFilter, CancellationToken cancellationToken);

    Task<GatewayResult<TableDescription>> DescribeTableAsync(
        ClientContext client, string connection, string table, CancellationToken cancellationToken);

    /// <summary>Exactly one plain SELECT/WITH; anything else → <see cref="BlockReason.RunQueryRequiresSingleSelect"/>.</summary>
    Task<GatewayResult<QueryResult>> RunQueryAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken);

    /// <summary>Any statements allowed by the connection's permissions.</summary>
    Task<GatewayResult<ExecutionResult>> ExecuteSqlAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken);

    /// <summary>
    /// Execution plan of exactly one plain SELECT/WITH (same rules as <see cref="RunQueryAsync"/>), without running
    /// it and without approval. Rows: one "PLAN" column, one plan line per row.
    /// </summary>
    Task<GatewayResult<QueryResult>> ExplainQueryAsync(
        ClientContext client, string connection, string sql, CancellationToken cancellationToken);

    /// <summary>Columns whose name matches <paramref name="pattern"/> (LIKE syntax), optionally in one schema.</summary>
    Task<GatewayResult<IReadOnlyList<ColumnMatch>>> FindColumnsAsync(
        ClientContext client, string connection, string pattern, string? schema, CancellationToken cancellationToken);

    /// <summary>Source of a database object, <paramref name="maxLines"/> lines from the 1-based <paramref name="startLine"/>.</summary>
    Task<GatewayResult<ObjectSource>> GetSourceAsync(
        ClientContext client, string connection, string objectName, int startLine, int maxLines,
        CancellationToken cancellationToken);

    /// <summary>Saved queries the client may run, optionally only those of one connection. Never includes the SQL.</summary>
    Task<GatewayResult<IReadOnlyList<SavedQuerySummary>>> ListSavedQueriesAsync(
        ClientContext client, string? connection, CancellationToken cancellationToken);

    /// <summary>Runs a saved query by name, binding <paramref name="parameters"/>. Invalid input → <see cref="BlockReason.SavedQueryInvalid"/>.</summary>
    Task<GatewayResult<ExecutionResult>> RunSavedQueryAsync(
        ClientContext client, string name, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken);
}

/// <summary>What the AI sees about a saved query: how to call it, never its SQL.</summary>
public sealed record SavedQuerySummary(
    string Name,
    string Description,
    string ConnectionName,
    IReadOnlyList<SavedQueryParameter> Parameters);

/// <summary>Global pause switch ("Pausar tudo").</summary>
public interface IGatewayControl
{
    bool IsPaused { get; }
    event EventHandler? Changed;
    void Pause();
    void Resume();
}

public sealed record ApprovalRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public required ClientContext Client { get; init; }
    public required string ConnectionName { get; init; }
    public EnvironmentKind Environment { get; init; }
    public IReadOnlyList<StatementKind> Operations { get; init; } = [];
    public IReadOnlyList<SqlPermission> Permissions { get; init; } = [];
    public required string Sql { get; init; }

    /// <summary>The analysed statements, so a grant can be matched statement by statement. Empty: no grant matches.</summary>
    public IReadOnlyList<SqlStatement> Statements { get; init; } = [];

    /// <summary>
    /// Null: approval before anything runs. A number: the statements already ran in an open transaction that
    /// affected this many rows; approving commits, denying or expiring rolls back.
    /// </summary>
    public int? PreviewAffectedRows { get; init; }

    /// <summary>Rows the optimizer expects the statements to touch, when estimated.</summary>
    public long? EstimatedRows { get; init; }

    /// <summary>Approval is asked only because the row estimate failed (<see cref="EstimateFailureAction.AskApproval"/>).</summary>
    public bool EstimateFailed { get; init; }

    /// <summary>Rows before and after the write, when the preview captured a sample.</summary>
    public PreviewSample? Sample { get; init; }
}

/// <summary>A temporary approval that lets similar requests from one client run without asking again.</summary>
public sealed record ApprovalGrant
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ClientId { get; init; }
    public required string ConnectionName { get; init; }
    public IReadOnlyList<StatementKind> Operations { get; init; } = [];

    /// <summary>Normalized tables the grant covers.</summary>
    public IReadOnlyList<string> Objects { get; init; } = [];

    public DateTimeOffset ExpiresAt { get; init; }
}

public enum ApprovalDecision
{
    Approved,
    Denied,
    Expired,

    /// <summary>The request's cancellation token fired (e.g. the AI disconnected).</summary>
    Cancelled,
}

/// <summary>Bridges the gateway (waiting) and the UI (deciding).</summary>
public interface IApprovalBroker
{
    /// <summary>Oldest first.</summary>
    IReadOnlyList<ApprovalRequest> Pending { get; }

    /// <summary>Raised when a new request starts waiting (UI shows dialog/notification).</summary>
    event EventHandler<ApprovalRequest>? Requested;

    /// <summary>Raised whenever <see cref="Pending"/> changes.</summary>
    event EventHandler? PendingChanged;

    /// <summary>Waits until resolved, expired (<see cref="ApprovalRequest.ExpiresAt"/>) or cancelled.</summary>
    Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken);

    /// <summary>Raised whenever <see cref="Grants"/> changes.</summary>
    event EventHandler? GrantsChanged;

    /// <summary>Active grants, soonest to expire first.</summary>
    IReadOnlyList<ApprovalGrant> Grants { get; }

    /// <summary>
    /// False when the request is no longer pending. When approved with <paramref name="grantFor"/>, similar
    /// requests run without asking until it elapses.
    /// </summary>
    bool Resolve(Guid requestId, bool approved, TimeSpan? grantFor = null);

    /// <summary>The active grant that covers <paramref name="request"/>, or null.</summary>
    ApprovalGrant? FindGrant(ApprovalRequest request);

    /// <summary>False when the grant no longer exists.</summary>
    bool Revoke(Guid grantId);

    void RevokeAll();
}

public enum RunningQueryState
{
    Running,

    /// <summary>Executed in a preview transaction, waiting for the user to approve or deny.</summary>
    AwaitingApproval,
}

public sealed record RunningQuery
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset StartedAt { get; init; }
    public required ClientContext Client { get; init; }
    public required string ConnectionName { get; init; }
    public required string Tool { get; init; }

    /// <summary>First 200 characters of the SQL.</summary>
    public string SqlPreview { get; init; } = "";

    public RunningQueryState State { get; init; } = RunningQueryState.Running;
}

public sealed record ClientSession
{
    public required string SessionKey { get; init; }
    public required ClientContext Client { get; init; }
    public DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset LastSeenAt { get; init; }
    public int RequestCount { get; init; }
}

/// <summary>Live view for the "Em uso" screen.</summary>
public interface IActivityMonitor
{
    event EventHandler? Changed;
    IReadOnlyList<RunningQuery> Running { get; }

    /// <summary>Sessions seen in the last 15 minutes, most recent first.</summary>
    IReadOnlyList<ClientSession> Sessions { get; }

    /// <summary>Called by the MCP layer on every request.</summary>
    void RecordClientActivity(ClientContext client);

    /// <summary>Registers a running query; dispose the result when it ends. <paramref name="cancellation"/> is cancelled by <see cref="Cancel"/>.</summary>
    IDisposable BeginQuery(RunningQuery query, CancellationTokenSource cancellation);

    /// <summary>False when the query is no longer running.</summary>
    bool Cancel(Guid runningQueryId);

    /// <summary>Changes the state shown for a running query. Does nothing when it is no longer running.</summary>
    void SetState(Guid runningQueryId, RunningQueryState state);
}

/// <summary>The MCP HTTP endpoint hosted inside the app.</summary>
public interface IMcpServer
{
    bool IsRunning { get; }
    int? Port { get; }
    string? LastError { get; }
    event EventHandler? StateChanged;

    /// <summary>Reads port and token requirement from <see cref="ISettingsStore"/>. Sets <see cref="LastError"/> instead of throwing when the port is busy.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();
}
