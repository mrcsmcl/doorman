using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// The statements <see cref="ManualTransaction"/> needs from an engine. A new provider adds one of these and a
/// BeginTransactionAsync of three lines (see SqlServerProvider.Transaction.cs).
/// </summary>
/// <param name="StateQuery">
/// One number: 1 while the transaction can still be committed. Also the check that the connection still answers, so engines
/// without such a state just select 1.
/// </param>
/// <param name="Setup">Run once right after the transaction starts; null when not needed.</param>
/// <param name="IdentityQuery">
/// The id of the current transaction, or null before its first change. For engines whose server code can commit without the
/// driver noticing (Oracle): an id that changes during a request means that happened.
/// </param>
/// <param name="BeforeCommit">Run right before the commit; null when not needed.</param>
/// <param name="Savepoint">Marks the start of a request.</param>
/// <param name="Restore">Undoes everything after the mark.</param>
/// <param name="Release">
/// Forgets the mark; null when a new one simply replaces it. Failing means the transaction it was in is over.
/// </param>
/// <param name="BeforeRequest">
/// Run after the mark, before the statements of each request; throwing refuses the request. Null when not needed.
/// </param>
internal sealed record TransactionDialect(
    string StateQuery,
    string? Setup = null,
    string? IdentityQuery = null,
    string? BeforeCommit = null,
    string Savepoint = "SAVEPOINT doorman_run",
    string Restore = "ROLLBACK TO SAVEPOINT doorman_run",
    string? Release = null,
    Func<DbConnection, DbTransaction, ExecutionRequest, CancellationToken, Task>? BeforeRequest = null);
