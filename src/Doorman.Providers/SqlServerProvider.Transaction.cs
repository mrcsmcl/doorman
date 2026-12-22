using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class SqlServerProvider : ITransactionalDatabaseProvider
{
    /// <remarks>
    /// XACT_ABORT off (a server may turn it on by default): an error or a cancel then leaves the transaction usable, and the
    /// savepoint undoes the request (a doomed one is rolled back by the server at the end of the batch). A procedure that leaves a BEGIN TRANSACTION open would turn the commit into a mere
    /// decrement of @@TRANCOUNT, so the extra levels are closed first.
    /// </remarks>
    private static readonly TransactionDialect Transactions = new(
        StateQuery: "SELECT CAST(XACT_STATE() AS int)",
        Setup: "SET XACT_ABORT OFF",
        BeforeCommit: "WHILE @@TRANCOUNT > 1 COMMIT TRANSACTION",
        Savepoint: "SAVE TRANSACTION doorman_run",
        Restore: "ROLLBACK TRANSACTION doorman_run");

    /// <inheritdoc />
    public bool DdlCommits => false;

    /// <inheritdoc />
    public async Task<IDatabaseTransaction> BeginTransactionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        await ManualTransaction.BeginAsync(
            await OpenAsync(profile, password, cancellationToken), Dialect, Transactions, cancellationToken);
}
