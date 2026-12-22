namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// The table a Console result set reads, as the SQL analyzer saw it (a plain SELECT of one table): the name as written, for
/// the provider's describe, and the select list in order. The app builds it from the analyzer's reader.
/// </summary>
public sealed record ConsoleEditSource(string Table, IReadOnlyList<ConsoleEditSourceItem> Items);

/// <summary>One select-list item: <c>*</c>, a bare column (name without quotes; <paramref name="Quoted"/> keeps its case), or an expression.</summary>
public sealed record ConsoleEditSourceItem(bool IsStar, string? Column, bool Quoted, string? Alias)
{
    public static ConsoleEditSourceItem Star { get; } = new(true, null, false, null);

    public static ConsoleEditSourceItem Expression { get; } = new(false, null, false, null);
}

/// <summary>Why a result set cannot be edited in the grid (beyond the SQL's own shape, which the analyzer judged).</summary>
public enum ConsoleEditRefusal
{
    None,
    VaultLocked,
    UnknownConnection,
    UnsupportedEngine,
    TableNotFound,
    View,
    NoPrimaryKey,

    /// <summary>A key column is not among the result's plain columns (<see cref="ConsoleEditPlan.RefusalColumn"/>).</summary>
    KeyNotInResult,

    /// <summary>A key column is masked and was not revealed (<see cref="ConsoleEditPlan.RefusalColumn"/>).</summary>
    KeyMasked,

    /// <summary>A key column has a type whose values cannot be matched exactly (<see cref="ConsoleEditPlan.RefusalColumn"/>).</summary>
    KeyType,

    /// <summary>The result's columns do not line up with the select list and the table.</summary>
    ColumnsMismatch,

    /// <summary>The table could not be described (database error, timeout).</summary>
    MetadataFailed,

    /// <summary>The open manual transaction changed the structure: reading the catalog from another connection would wait for it.</summary>
    StructureChanged,
}

/// <summary>How the grid edits a column's values and the app binds them.</summary>
public enum ConsoleValueKind
{
    Text,
    Integer,
    Decimal,
    Float,
    Boolean,
    Date,
    DateTime,

    /// <summary>A timestamp with time zone read as UTC (PostgreSQL timestamptz): typed and bound as UTC.</summary>
    DateTimeUtc,
    DateTimeOffset,
    Time,

    /// <summary>Anything else that takes its text form (uuid, json, enum...): bound as text (PostgreSQL casts it).</summary>
    Other,
}

/// <summary>Why a column of an editable result cannot be edited.</summary>
public enum ConsoleColumnLock
{
    None,

    /// <summary>Not a plain column of the table (an expression, a literal, an alias of something else).</summary>
    Expression,

    /// <summary>The same table column appears more than once in the result.</summary>
    Duplicate,

    /// <summary>Masked and not revealed.</summary>
    Masked,
    Lob,
    Binary,
    RowVersion,
    Computed,
    Identity,
    UnsupportedType,
}

/// <summary>Identity and computed flags of a table's columns, read from the catalog.</summary>
public sealed record ConsoleColumnFlags(bool IsIdentity, bool IsComputed);

/// <summary>One column of a result set, as the grid may edit it.</summary>
/// <param name="Index">Position in the result set.</param>
/// <param name="Name">The result's column name.</param>
/// <param name="BaseName">The table column (stored spelling); null for an expression.</param>
/// <param name="Generated">Identity, computed or row version: the database fills it, never written by an INSERT.</param>
/// <param name="CastType">PostgreSQL type the bound text is cast to (uuid, json...); null when the value binds as is.</param>
public sealed record ConsoleEditColumn(
    int Index,
    string Name,
    string? BaseName,
    string DataType,
    ConsoleValueKind ValueKind,
    ConsoleColumnLock Lock,
    bool IsKey,
    bool Generated,
    string? CastType)
{
    public bool IsEditable => Lock == ConsoleColumnLock.None;
}

/// <summary>
/// Whether and how a result set can be edited: the table (stored spelling), every result column with its lock, and the
/// primary key (result indexes, in key order). Built by <see cref="ConsoleService.PrepareEditAsync"/>.
/// </summary>
public sealed record ConsoleEditPlan
{
    public Guid ConnectionId { get; init; }

    public DatabaseKind Kind { get; init; }

    public ConsoleEditRefusal Refusal { get; init; }

    /// <summary>The column a refusal is about, when there is one.</summary>
    public string? RefusalColumn { get; init; }

    /// <summary>The table's schema as stored; null until the table was described.</summary>
    public string? Schema { get; init; }

    /// <summary>The table's name as stored; null until the table was described.</summary>
    public string? Table { get; init; }

    public IReadOnlyList<ConsoleEditColumn> Columns { get; init; } = [];

    /// <summary>Result indexes of the primary key columns, in key order. Empty unless editable.</summary>
    public IReadOnlyList<int> Key { get; init; } = [];

    public bool CanEdit => Refusal == ConsoleEditRefusal.None;

    /// <summary>"Copiar como INSERT": the table and the result's plain columns are known.</summary>
    public bool CanCopyInsert => Table is not null && Columns.Any(column => column.BaseName is not null);

    internal static ConsoleEditPlan Refused(Guid connectionId, DatabaseKind kind, ConsoleEditRefusal refusal, string? column = null) =>
        new() { ConnectionId = connectionId, Kind = kind, Refusal = refusal, RefusalColumn = column };
}

/// <summary>What a pending change does to a row.</summary>
public enum ConsoleChangeKind
{
    Update,
    Insert,
    Delete,
}

/// <summary>
/// One pending change of the grid. <paramref name="Row"/> is the row of the result set for an update or a delete (its key is
/// read from the result the app holds, never from the page); ignored for an insert.
/// </summary>
public sealed record ConsoleRowChange(ConsoleChangeKind Kind, int Row, IReadOnlyList<ConsoleCellChange> Cells);

/// <summary>A value typed for a column (result index): text as the owner typed it (pt-BR), or null for SQL NULL.</summary>
public sealed record ConsoleCellChange(int Column, string? Text);

/// <summary>What is wrong with a pending change.</summary>
public enum ConsoleEditErrorKind
{
    /// <summary>The column cannot be edited (or the result cannot).</summary>
    NotEditable,

    /// <summary>The row is not in the result set any more.</summary>
    RowNotFound,

    /// <summary>The value on screen was cut or had line breaks: it cannot be edited from the grid.</summary>
    LongValue,

    /// <summary>A new row with no value.</summary>
    EmptyInsert,

    /// <summary>The same row changed twice (an update and a delete).</summary>
    DuplicateChange,

    InvalidInteger,
    InvalidNumber,
    InvalidDate,
    InvalidBoolean,
    InvalidTime,
}

/// <summary>A refused change: its index in the list given, and the column (result index) or -1 for the whole row.</summary>
public sealed record ConsoleEditError(int Change, int Column, ConsoleEditErrorKind Kind);

/// <summary>
/// The statements that save a set of changes: deletes, then updates, then inserts, each on one row by its whole primary key,
/// every value a bound parameter. Built only by <see cref="ConsoleEditSql.Build"/>.
/// </summary>
public sealed record ConsoleEditBatch
{
    internal ConsoleEditBatch()
    {
    }

    /// <summary>The statements as shown to the owner and recorded (encrypted) in the history: placeholders, never values.</summary>
    public required string Sql { get; init; }

    public required IReadOnlyList<SqlStatement> Statements { get; init; }

    public required IReadOnlyDictionary<string, object?> Parameters { get; init; }

    /// <summary>For each statement, the index of the change it saves.</summary>
    public required IReadOnlyList<int> Changes { get; init; }

    public int Updates { get; init; }

    public int Inserts { get; init; }

    public int Deletes { get; init; }
}

/// <summary>The outcome of <see cref="ConsoleEditSql.Build"/>: the batch, or the errors that stop it.</summary>
public sealed record ConsoleEditBuild(ConsoleEditBatch? Batch, IReadOnlyList<ConsoleEditError> Errors)
{
    public bool IsValid => Batch is not null && Errors.Count == 0;
}

/// <summary>The outcome of <see cref="ConsoleService.SaveEditsAsync"/>.</summary>
public sealed record ConsoleSaveResult
{
    public RequestOutcome Outcome { get; init; }

    public BlockReason? Reason { get; init; }

    /// <summary>The database error, for the owner.</summary>
    public string? Detail { get; init; }

    /// <summary>The change whose statement failed or did not affect exactly one row; null when none was singled out.</summary>
    public int? FailedChange { get; init; }

    /// <summary>Rows the failing statement affected, when it ran but did not affect exactly one.</summary>
    public int? FailedRows { get; init; }

    /// <summary>Saved in the manual transaction (pending until its commit), or failed there, undoing only these changes.</summary>
    public bool InTransaction { get; init; }

    public ConsoleTransactionNote Transaction { get; init; }

    public bool IsSuccess => Outcome == RequestOutcome.Executed;
}
