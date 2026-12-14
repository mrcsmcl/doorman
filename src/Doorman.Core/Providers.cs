namespace Doorman.Core;

public sealed record TableInfo(string Schema, string Name, string Type, string? Comment);

public sealed record ColumnDescription
{
    public required string Name { get; init; }
    public required string DataType { get; init; }
    public bool IsNullable { get; init; }
    public int? Length { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public string? Comment { get; init; }
}

public sealed record ForeignKeyDescription(
    string Name,
    IReadOnlyList<string> Columns,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedColumns);

public sealed record IndexDescription(string Name, IReadOnlyList<string> Columns, bool IsUnique);

public sealed record TableDescription
{
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>"TABLE" or "VIEW".</summary>
    public required string Type { get; init; }

    public string? Comment { get; init; }
    public IReadOnlyList<ColumnDescription> Columns { get; init; } = [];
    public IReadOnlyList<string> PrimaryKey { get; init; } = [];
    public IReadOnlyList<ForeignKeyDescription> ForeignKeys { get; init; } = [];
    public IReadOnlyList<IndexDescription> Indexes { get; init; } = [];
}

/// <summary>Result of checking what the database user is allowed to do.</summary>
public sealed record PrivilegeReport
{
    /// <summary>True when the user can change data or structure somewhere.</summary>
    public bool CanWrite { get; init; }

    /// <summary>Short technical facts (privilege/role names), e.g. "INSERT ANY TABLE", "db_datawriter".</summary>
    public IReadOnlyList<string> Findings { get; init; } = [];

    /// <summary>Server version string, for display.</summary>
    public string? ServerVersion { get; init; }
}

/// <summary>
/// Talks to one database engine. Implementations open a new connection per call and never log SQL,
/// passwords or results. Database errors propagate as <see cref="System.Data.Common.DbException"/>;
/// cancellation and timeouts as <see cref="OperationCanceledException"/>.
/// </summary>
public interface IDatabaseProvider
{
    DatabaseKind Kind { get; }

    string BuildConnectionString(ConnectionProfile profile, string? password);

    /// <summary>Opens and closes a connection. Returns the server version.</summary>
    Task<string> TestConnectionAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken);

    Task<PrivilegeReport> CheckPrivilegesAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken);

    /// <summary>Tables and views. <paramref name="nameFilter"/> uses LIKE syntax ('%').</summary>
    Task<IReadOnlyList<TableInfo>> ListTablesAsync(
        ConnectionProfile profile, string? password, string? schema, string? nameFilter, int maxResults,
        CancellationToken cancellationToken);

    /// <summary><paramref name="table"/> is "SCHEMA.TABLE" or "TABLE". Null when not found.</summary>
    Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken);

    Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Execution plan of one plain read, without executing it. Returns one column named "PLAN", one line per row.
    /// </summary>
    Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs a write request (INSERT/UPDATE/DELETE/MERGE only) in one transaction, then calls
    /// <paramref name="confirm"/> with the result while the transaction is still open: commits when it returns
    /// true, rolls back otherwise (also on any exception). The affected-rows limit is checked before confirm.
    /// </summary>
    Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken);

    /// <summary>
    /// Columns whose name matches <paramref name="pattern"/> (LIKE syntax, '%'), optionally in one schema,
    /// at most <paramref name="limit"/> matches.
    /// </summary>
    Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken);

    /// <summary>Source of a view, procedure, function, package, trigger... Null when not found.</summary>
    Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken);

    /// <summary>
    /// Rows the optimizer expects <paramref name="statement"/> to touch, without running it.
    /// Null when the engine gives no estimate.
    /// </summary>
    Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken);
}

/// <summary>One column found by <see cref="IDatabaseProvider.FindColumnsAsync"/>.</summary>
public sealed record ColumnMatch(string Schema, string Table, string Column, string DataType);

/// <summary>Source text of a database object, one entry per line.</summary>
public sealed record ObjectSource
{
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>VIEW, PROCEDURE, FUNCTION, PACKAGE, TRIGGER...</summary>
    public required string Type { get; init; }

    /// <summary>
    /// Source lines. Providers return all of them; the gateway slices the requested range and sets
    /// <see cref="StartLine"/> and <see cref="TotalLines"/>.
    /// </summary>
    public IReadOnlyList<string> Lines { get; init; } = [];

    /// <summary>1-based number of the first entry of <see cref="Lines"/>.</summary>
    public int StartLine { get; init; } = 1;

    /// <summary>Number of lines of the whole object; 0 when the provider did not count them.</summary>
    public int TotalLines { get; init; }

    /// <summary>True when the engine hides the source (wrapped Oracle code, encrypted SQL Server modules).</summary>
    public bool IsEncrypted { get; init; }
}

public interface IDatabaseProviderFactory
{
    /// <summary>Kinds that have a registered provider. Screens offer only these.</summary>
    IReadOnlyCollection<DatabaseKind> SupportedKinds { get; }

    IDatabaseProvider Get(DatabaseKind kind);
}
