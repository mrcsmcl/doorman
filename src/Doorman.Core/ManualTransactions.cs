namespace Doorman.Core;

/// <summary>
/// Optional part of an <see cref="IDatabaseProvider"/>: a transaction kept open between requests, for the owner's Console
/// (never for the AIs). A provider that does not implement it only runs requests that commit by themselves.
/// </summary>
public interface ITransactionalDatabaseProvider
{
    /// <summary>True when DDL commits the open transaction by itself (Oracle, MySQL).</summary>
    bool DdlCommits { get; }

    /// <summary>Opens a connection of its own and starts a transaction on it. The result must be disposed.</summary>
    Task<IDatabaseTransaction> BeginTransactionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken);
}

/// <summary>
/// One connection with one open transaction. Not thread-safe: one call at a time. Nothing is ever committed except by
/// <see cref="CommitAsync"/>, or by code the database itself runs (a procedure with a COMMIT), which is detected.
/// Disposing it rolls back what is still open.
/// </summary>
public interface IDatabaseTransaction : IAsyncDisposable
{
    /// <summary>
    /// False once it is over: committed, rolled back, ended by the database (an error that dooms it, a procedure) or lost with
    /// the connection.
    /// </summary>
    bool IsOpen { get; }

    /// <summary>
    /// True when, during the last <see cref="ExecuteAsync"/>, code run by the database ended the transaction the earlier
    /// requests were in, and what came after it is pending in a new one (<see cref="IsOpen"/> is still true).
    /// </summary>
    bool WasRestarted { get; }

    /// <summary>
    /// Runs the statements inside the open transaction (<see cref="ExecutionRequest.ReadOnly"/> is ignored). When one fails,
    /// the call is cancelled or <paramref name="accept"/> returns false, only what this call changed is undone: earlier calls stay pending.
    /// Errors propagate as in <see cref="IDatabaseProvider"/>, after <see cref="IsOpen"/> was brought up to date.
    /// </summary>
    Task<DatabaseTransactionRun> ExecuteAsync(
        ExecutionRequest request, Func<ExecutionResult, bool>? accept, CancellationToken cancellationToken);

    /// <summary>
    /// Commits and closes the connection. Throws the database error when it refused (nothing was committed), or
    /// <see cref="CommitOutcomeUnknownException"/> when the connection was lost before the answer. Over either way.
    /// </summary>
    Task CommitAsync();

    /// <summary>Rolls everything back and closes the connection. Never throws; closing alone makes the server roll back.</summary>
    Task RollbackAsync();
}

/// <summary>What one <see cref="IDatabaseTransaction.ExecuteAsync"/> did.</summary>
/// <param name="Result">The statements' results; <see cref="ExecutionResult.Committed"/> is always false.</param>
/// <param name="Accepted">False when the accept callback refused the result: this call's changes were undone.</param>
public sealed record DatabaseTransactionRun(ExecutionResult Result, bool Accepted);

/// <summary>The transaction ended before the statements could run in it: none of the remaining ones was sent.</summary>
public sealed class DatabaseTransactionEndedException()
    : Exception("The transaction was ended by the database or lost with the connection.");

/// <summary>The connection failed while committing: the changes may or may not have been committed.</summary>
public sealed class CommitOutcomeUnknownException(Exception inner)
    : Exception("The connection failed during the commit; its outcome is unknown.", inner);
