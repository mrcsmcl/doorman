using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class OracleProvider : ITransactionalDatabaseProvider
{
    private static readonly TransactionDialect Transactions = new(
        StateQuery: "SELECT 1 FROM DUAL",
        IdentityQuery: "SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID FROM DUAL");

    /// <summary>Oracle commits before and after every DDL statement, even one that fails.</summary>
    public bool DdlCommits => true;

    /// <inheritdoc />
    public async Task<IDatabaseTransaction> BeginTransactionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        await ManualTransaction.BeginAsync(
            await OpenAsync(profile, password, cancellationToken), Dialect, Transactions, cancellationToken);
}
