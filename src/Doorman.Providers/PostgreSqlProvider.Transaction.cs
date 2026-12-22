using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class PostgreSqlProvider : ITransactionalDatabaseProvider
{
    /// <remarks>
    /// Any error aborts the whole transaction until ROLLBACK TO SAVEPOINT, which the savepoint of each request allows. Without
    /// it, COMMIT would silently roll back.
    /// </remarks>
    private static readonly TransactionDialect Transactions = new(
        StateQuery: "SELECT 1",
        Release: "RELEASE SAVEPOINT doorman_run");

    /// <inheritdoc />
    public bool DdlCommits => false;

    /// <inheritdoc />
    public async Task<IDatabaseTransaction> BeginTransactionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        await ManualTransaction.BeginAsync(
            await OpenAsync(profile, password, cancellationToken), Dialect, Transactions, cancellationToken);
}
