namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>What a Console run had to do with the manual transaction, when there is something to say about it.</summary>
public enum ConsoleTransactionNote
{
    None,

    /// <summary>This run opened the transaction.</summary>
    Opened,

    /// <summary>Code run by the database ended the transaction midway; what came after it is pending in a new one.</summary>
    Restarted,

    /// <summary>The transaction is over (ended by the database or lost with the connection).</summary>
    Ended,

    /// <summary>Not run: the open transaction belongs to another connection.</summary>
    OtherConnection,

    /// <summary>Not run: the engine's provider has no manual transactions.</summary>
    Unsupported,

    /// <summary>Not run: the open transaction changed the structure, which would make another connection wait for it.</summary>
    StructureChanged,
}

/// <summary>The open manual transaction, as the page shows it.</summary>
public sealed record ConsoleTransactionInfo
{
    public required Guid ConnectionId { get; init; }

    public required string ConnectionName { get; init; }

    public required DateTimeOffset OpenedAt { get; init; }

    /// <summary>True when it runs as the connection's write user (reads included); false: the main user.</summary>
    public bool UsesWriteUser { get; init; }

    /// <summary>Open for longer than <see cref="ConsoleService.LongTransactionAfter"/>.</summary>
    public bool IsLong { get; init; }
}

/// <summary>Why a manual transaction ended, or is being asked about.</summary>
public enum ConsoleTransactionCause
{
    /// <summary>The Commit or Rollback button.</summary>
    Owner,

    /// <summary>Back to the automatic mode.</summary>
    ModeChange,

    ConnectionChange,

    TabClose,

    /// <summary>Another page of the app.</summary>
    PageClose,

    /// <summary>The owner locks the vault.</summary>
    VaultLock,

    /// <summary>The vault locks by itself (idle, Windows locked): nothing can stop it.</summary>
    AutomaticVaultLock,

    AppClose,

    /// <summary>The app closes for an update already handed to the installer: nothing can stop it.</summary>
    AppUpdate,

    /// <summary>The owner agreed to run DDL on an engine where it commits.</summary>
    Ddl,

    /// <summary>The database ended it, or the connection was lost.</summary>
    Database,
}

/// <summary>How a manual transaction ended.</summary>
public enum ConsoleTransactionOutcome
{
    Committed,

    RolledBack,

    /// <summary>The database refused the commit: nothing was committed.</summary>
    CommitRefused,

    /// <summary>Nobody can tell: the connection failed during the commit, or code run by the database ended the transaction.</summary>
    Unknown,
}

/// <summary>A manual transaction that ended.</summary>
/// <param name="Detail">The database's message, for <see cref="ConsoleTransactionOutcome.CommitRefused"/>. Shown to the owner only.</param>
public sealed record ConsoleTransactionEnd(
    ConsoleTransactionInfo Transaction, ConsoleTransactionOutcome Outcome, ConsoleTransactionCause Cause, string? Detail = null);

/// <summary>What the owner is asked before leaving an open transaction.</summary>
/// <param name="CanCancel">False when what triggered the question cannot be stopped.</param>
/// <param name="AnswerWithin">Without an answer in this time it is rolled back; null: no limit.</param>
public sealed record ConsoleTransactionQuestion(
    ConsoleTransactionInfo Transaction, ConsoleTransactionCause Cause, bool CanCancel, TimeSpan? AnswerWithin);

/// <summary>The owner's answer to a <see cref="ConsoleTransactionQuestion"/>.</summary>
public enum ConsoleTransactionAnswer
{
    /// <summary>No answer: rolled back.</summary>
    None,

    Commit,

    Rollback,

    /// <summary>Stay: the transaction remains open and what triggered the question does not happen.</summary>
    Cancel,
}

/// <summary>Asks the owner about the open manual transaction (the app shows dialogs).</summary>
public interface IConsoleTransactionPrompt
{
    /// <summary>Commit, Rollback or Cancel. The token is cancelled when the time to answer is over. An exception counts as no answer.</summary>
    Task<ConsoleTransactionAnswer> AskAsync(ConsoleTransactionQuestion question, CancellationToken cancellationToken);

    /// <summary>True only when the owner agreed to run DDL that commits the open transaction.</summary>
    Task<bool> ConfirmDdlCommitAsync(ConsoleTransactionInfo transaction, CancellationToken cancellationToken);
}

/// <summary>Tables were created, changed or dropped on a connection.</summary>
/// <param name="IsCertain">True for DDL; false for code, which may have done it.</param>
public sealed record ConsoleStructureChange(Guid ConnectionId, bool IsCertain);
