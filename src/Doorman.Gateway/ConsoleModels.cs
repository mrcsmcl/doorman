namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>What the Console asks <see cref="ConsoleService"/> to run.</summary>
public sealed record ConsoleRequest
{
    /// <summary>The connection, by id (the Console picks from the saved connections).</summary>
    public required Guid ConnectionId { get; init; }

    /// <summary>SQL typed by the owner. One or more statements.</summary>
    public required string Sql { get; init; }

    /// <summary>
    /// Columns the owner revealed in this tab ("Revelar"): left unmasked, by name and by content. Each reveal is recorded
    /// with <see cref="ConsoleService.RecordReveal"/> when the owner confirms it. Compared without case.
    /// </summary>
    public IReadOnlyCollection<string> RevealedColumns { get; init; } = [];

    /// <summary>
    /// Values for the statement's named parameters (<c>:name</c> / <c>@name</c>), by name without the prefix. The provider
    /// binds them; they are never written into the SQL and never recorded.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// Rows to read per result set instead of the Console setting ("Buscar mais"), at most
    /// <see cref="ConsoleService.MaxRowsCeiling"/>. Null: the setting.
    /// </summary>
    public int? MaxRows { get; init; }

    /// <summary>
    /// Manual mode: a write opens the manual transaction instead of committing. With one open on the connection, everything
    /// runs in it whatever this says.
    /// </summary>
    public bool Manual { get; init; }
}

/// <summary>The outcome of one Console execution, as the page shows it.</summary>
public sealed record ConsoleResult
{
    public RequestOutcome Outcome { get; init; }

    public BlockReason? Reason { get; init; }

    /// <summary>
    /// Technical detail for the owner: the analyzer's message, the statement kind refused or the database error. Shown in
    /// the Console only; the history keeps the database error encrypted, like for AI requests.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>Result sets (masked) and affected rows, when it ran.</summary>
    public ExecutionResult? Execution { get; init; }

    /// <summary>True when the request was treated as a write (anything but plain reads).</summary>
    public bool IsWrite { get; init; }

    /// <summary>The plan, for <see cref="ConsoleService.ExplainAsync"/>: one column "PLAN", one line per row.</summary>
    public QueryResult? Plan { get; init; }

    /// <summary>For a database error: the 0-based index of the statement that failed, when the provider said.</summary>
    public int? ErrorStatement { get; init; }

    /// <summary>For a database error: the 1-based line within the failing statement, when the database said.</summary>
    public int? ErrorLine { get; init; }

    /// <summary>For a database error: the 1-based character within the failing statement, when the database said.</summary>
    public int? ErrorPosition { get; init; }

    /// <summary>Rows per result set this execution read at most (the setting or the request's override).</summary>
    public int MaxRows { get; init; }

    /// <summary>It ran in the manual transaction (or failed there): what it changed is pending, not committed.</summary>
    public bool InTransaction { get; init; }

    public ConsoleTransactionNote Transaction { get; init; }

    public bool IsSuccess => Outcome == RequestOutcome.Executed;
}

/// <summary>What the owner is asked to confirm before a write runs on a production connection.</summary>
public sealed record ConsoleWriteConfirmation
{
    public required string ConnectionName { get; init; }

    public EnvironmentKind Environment { get; init; }

    /// <summary>The SQL exactly as it will be sent.</summary>
    public required string Sql { get; init; }

    /// <summary>Distinct statement kinds, in order of appearance.</summary>
    public IReadOnlyList<StatementKind> Operations { get; init; } = [];
}

/// <summary>Asks the owner (the app shows a dialog with the SQL) before a Console write on production runs.</summary>
public interface IConsoleWriteConfirmer
{
    /// <summary>True only when the owner said yes. False, or an exception, means nothing runs.</summary>
    Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken);
}

/// <summary>Values the app hands to <see cref="ConsoleService"/>.</summary>
/// <param name="ClientName">Name the history shows for Console requests (from the app's resources).</param>
public sealed record ConsoleServiceOptions(string ClientName);
