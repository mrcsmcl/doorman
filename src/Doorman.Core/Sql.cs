namespace Doorman.Core;

public enum StatementKind
{
    Select,
    Insert,
    Update,
    Delete,
    Merge,
    Ddl,

    /// <summary>PL/SQL anonymous block or T-SQL batch with control flow.</summary>
    ProceduralBlock,

    /// <summary>EXEC / EXECUTE / CALL.</summary>
    Execute,

    /// <summary>COMMIT, ROLLBACK, SAVEPOINT, SET TRANSACTION. Always rejected.</summary>
    TransactionControl,

    /// <summary>Anything not recognized (ALTER SESSION, SET, USE...). Always rejected.</summary>
    Other,
}

/// <summary>One statement found in the SQL text sent by the AI.</summary>
public sealed record SqlStatement
{
    /// <summary>
    /// Text to send to the database: comments kept, trailing ';' and '/' terminators removed for plain
    /// statements, final ';' kept for PL/SQL blocks (they need it).
    /// </summary>
    public required string Text { get; init; }

    public StatementKind Kind { get; init; }

    /// <summary>FOR UPDATE, LOCK TABLE or locking table hints.</summary>
    public bool HasRowLocking { get; init; }

    /// <summary>Oracle "obj@dblink", SQL Server four-part names, OPENQUERY/OPENROWSET/OPENDATASOURCE.</summary>
    public bool UsesRemoteObjects { get; init; }

    /// <summary>SQL Server SELECT ... INTO (creates a table).</summary>
    public bool IsSelectInto { get; init; }

    /// <summary>
    /// Best-effort list of tables/views referenced, normalized: quotes/brackets removed, Oracle unquoted
    /// names upper-cased, "SCHEMA.NAME" when a schema was written. CTE names excluded.
    /// </summary>
    public IReadOnlyList<string> ReferencedObjects { get; init; } = [];

    /// <summary>A plain read: SELECT/WITH without INTO and without row locking.</summary>
    public bool IsRead => Kind == StatementKind.Select && !IsSelectInto && !HasRowLocking;
}

public sealed record SqlAnalysis
{
    public IReadOnlyList<SqlStatement> Statements { get; init; } = [];

    /// <summary>Permissions needed to run all statements (empty for a single plain read).</summary>
    public IReadOnlySet<SqlPermission> RequiredPermissions { get; init; } = new HashSet<SqlPermission>();

    /// <summary>English message for the AI when the SQL cannot be run at all. Null when valid.</summary>
    public string? Error { get; init; }

    /// <summary><see cref="BlockReason.ParseError"/> or <see cref="BlockReason.StatementNotAllowed"/> when invalid.</summary>
    public BlockReason? ErrorReason { get; init; }

    public bool IsValid => Error is null;

    /// <summary>Valid, non-empty, and every statement is a plain read.</summary>
    public bool IsReadOnly => IsValid && Statements.Count > 0 && Statements.All(s => s.IsRead);
}

public interface ISqlAnalyzer
{
    /// <summary>Splits and classifies SQL. Never throws for bad input; reports it in <see cref="SqlAnalysis.Error"/>.</summary>
    SqlAnalysis Analyze(string sql, DatabaseKind dialect);
}
