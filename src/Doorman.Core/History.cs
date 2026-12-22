namespace Doorman.Core;

public enum RequestOutcome
{
    Executed,

    /// <summary>Stopped by a rule (vault locked, paused, permission, limits...).</summary>
    Blocked,

    /// <summary>The user denied the approval or let it expire.</summary>
    Denied,

    /// <summary>Database error or timeout.</summary>
    Failed,

    /// <summary>Cancelled by the user from the "Em uso" screen.</summary>
    Cancelled,
}

/// <summary>Why a request did not execute. Translated in the UI by enum name.</summary>
public enum BlockReason
{
    VaultLocked,
    Paused,
    UnknownConnection,
    ConnectionDisabled,
    ClientNotAllowed,
    RateLimited,
    ParseError,
    StatementNotAllowed,
    RunQueryRequiresSingleSelect,
    SchemaNotAllowed,
    TableBlocked,
    DdlMustBeAlone,
    PermissionDenied,
    ApprovalDenied,
    ApprovalExpired,
    Timeout,
    CancelledByUser,
    AffectedRowsLimitExceeded,
    DatabaseError,

    /// <summary>The AI client is read-only and the SQL is not a plain read.</summary>
    ClientReadOnly,

    /// <summary>A saved query does not exist, or a parameter is missing or has the wrong type.</summary>
    SavedQueryInvalid,
}

/// <summary>Who started a request recorded in the history.</summary>
public enum RequestOrigin
{
    /// <summary>An AI client, through the MCP tools and the <see cref="IQueryGateway"/>.</summary>
    Ai,

    /// <summary>The owner, from the SQL Console page of the app.</summary>
    Console,

    /// <summary>A call to the AI assistant made by the owner. Never counted in <see cref="HistoryStats"/>.</summary>
    Assistant,
}

/// <summary>One call to the AI assistant: who answered and how much went through, never the content.</summary>
/// <param name="Provider">Kind of provider.</param>
/// <param name="Model">Model name, as configured.</param>
/// <param name="InputChars">Characters sent.</param>
/// <param name="OutputChars">Characters received, also when the answer was cut short.</param>
/// <param name="EstimatedCostUsd">Null when the price is not known.</param>
public sealed record AssistantUsage(
    AssistantProvider Provider, string Model, int InputChars, int OutputChars, decimal? EstimatedCostUsd);

/// <summary>One request made by an AI or from the Console. Query results are never stored.</summary>
public sealed record HistoryEntry
{
    public long Id { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public Guid? ClientId { get; init; }
    public required string ClientName { get; init; }
    public Guid? ConnectionId { get; init; }
    public string? ConnectionName { get; init; }

    /// <summary>MCP tool name (list_connections, run_query, execute_sql...), or "console" / "console_reveal" for the Console, "assistant_..." for the assistant.</summary>
    public required string Tool { get; init; }

    /// <summary>Comma-separated <see cref="StatementKind"/> names, e.g. "Update,Select". Empty when there was no SQL.</summary>
    public string Operations { get; init; } = "";

    /// <summary>SQL text encrypted by the vault. Null when there was no SQL or the vault was locked.</summary>
    public byte[]? EncryptedSql { get; init; }

    public long? DurationMs { get; init; }
    public int? RowCount { get; init; }
    public int? AffectedRows { get; init; }
    public RequestOutcome Outcome { get; init; }
    public BlockReason? Reason { get; init; }

    /// <summary>Non-sensitive detail for the reason, e.g. the permission or table name.</summary>
    public string? ReasonDetail { get; init; }

    /// <summary>Database error message encrypted by the vault (it may contain data values).</summary>
    public byte[]? EncryptedError { get; init; }

    /// <summary>Rows the optimizer estimated for the statements, when it was asked.</summary>
    public long? EstimatedRows { get; init; }

    /// <summary>True when an active grant let the request run without asking.</summary>
    public bool ViaGrant { get; init; }

    /// <summary>Who started the request.</summary>
    public RequestOrigin Origin { get; init; } = RequestOrigin.Ai;

    /// <summary>Set only when <see cref="Origin"/> is <see cref="RequestOrigin.Assistant"/>.</summary>
    public AssistantUsage? Assistant { get; init; }
}

public sealed record HistoryFilter
{
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public Guid? ConnectionId { get; init; }
    public Guid? ClientId { get; init; }
    public RequestOutcome? Outcome { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 100;
}

/// <summary>Items ordered newest first.</summary>
public sealed record HistoryPage(IReadOnlyList<HistoryEntry> Items, int TotalCount);

public sealed record HourlyBucket(DateTimeOffset HourStart, int Executed, int NotExecuted);

/// <summary>Requests to the databases. Calls to the AI assistant are left out.</summary>
public sealed record HistoryStats
{
    public int Total { get; init; }
    public int Executed { get; init; }
    public int Blocked { get; init; }
    public int Denied { get; init; }
    public int Failed { get; init; }
    public int Cancelled { get; init; }

    /// <summary>Average duration of executed requests; 0 when none.</summary>
    public double AverageDurationMs { get; init; }

    /// <summary>One bucket per hour from the hour containing "since" up to the hour containing "until", zero-filled.</summary>
    public IReadOnlyList<HourlyBucket> PerHour { get; init; } = [];

    /// <summary>The five slowest executed requests of the day, slowest first.</summary>
    public IReadOnlyList<HistoryEntry> SlowestToday { get; init; } = [];

    /// <summary>Requests blocked today, counted by client name.</summary>
    public IReadOnlyDictionary<string, int> BlockedByClient { get; init; } = new Dictionary<string, int>();
}
