namespace Doorman.Core;

public sealed record ColumnInfo(string Name, string DataType);

/// <summary>
/// Rows of one result set. Values are normalized by the provider to: null, string, bool, long, decimal,
/// double, DateTime, DateTimeOffset or TimeSpan. Binary → "&lt;binary N bytes&gt;". Text LOBs → at most
/// 4,000 characters (suffix "…" when cut). Oracle NUMBER that does not fit a decimal → string.
/// </summary>
public sealed record QueryResult
{
    public IReadOnlyList<ColumnInfo> Columns { get; init; } = [];
    public IReadOnlyList<object?[]> Rows { get; init; } = [];

    /// <summary>True when more rows existed than the limit allowed.</summary>
    public bool Truncated { get; init; }

    /// <summary>Names of columns whose values were masked by the gateway.</summary>
    public IReadOnlyList<string> MaskedColumns { get; init; } = [];
}

public sealed record StatementResult
{
    public int Index { get; init; }
    public StatementKind Kind { get; init; }

    /// <summary>Rows, for statements that return a result set.</summary>
    public QueryResult? Result { get; init; }

    /// <summary>Rows affected, for DML.</summary>
    public int? AffectedRows { get; init; }

    public long ElapsedMs { get; init; }

    /// <summary>Rows of the affected table before and after a write, when a sample was requested.</summary>
    public PreviewSample? Sample { get; init; }
}

/// <summary>A few rows of the table a write touched, before and after it ran.</summary>
public sealed record PreviewSample
{
    public IReadOnlyList<ColumnInfo> Columns { get; init; } = [];
    public IReadOnlyList<object?[]> Before { get; init; } = [];
    public IReadOnlyList<object?[]> After { get; init; } = [];

    /// <summary>True when more rows were affected than the sample holds.</summary>
    public bool Truncated { get; init; }
}

public sealed record ExecutionRequest
{
    public required IReadOnlyList<SqlStatement> Statements { get; init; }

    /// <summary>
    /// True: read-only transaction that is always rolled back (Oracle SET TRANSACTION READ ONLY).
    /// False: one transaction committed only if every statement succeeded and limits held.
    /// </summary>
    public bool ReadOnly { get; init; }

    public int MaxRows { get; init; } = 500;
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Applies to the sum of affected rows of INSERT/UPDATE/DELETE/MERGE statements.</summary>
    public int MaxAffectedRows { get; init; } = 100;

    /// <summary>Values bound by the provider to the statement's parameters, never concatenated into the SQL.</summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>Rows to capture before and after a write for the preview. 0 = no sample.</summary>
    public int SampleRows { get; init; }
}

public sealed record ExecutionResult
{
    public IReadOnlyList<StatementResult> Statements { get; init; } = [];
    public bool Committed { get; init; }
}

/// <summary>Thrown by providers after rolling back when DML affected more rows than allowed.</summary>
public sealed class AffectedRowsLimitExceededException(int limit, int actual)
    : Exception($"The statements affected {actual} rows, above the limit of {limit}. Everything was rolled back.")
{
    public int Limit { get; } = limit;
    public int Actual { get; } = actual;
}
