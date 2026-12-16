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
