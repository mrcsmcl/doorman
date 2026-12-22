using System.Data.Common;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers;

public sealed partial class MySqlProvider : ITransactionalDatabaseProvider
{
    /// <remarks>
    /// The server does not say when it ends the transaction (a procedure that commits, a deadlock, a lock wait timeout where
    /// innodb_rollback_on_timeout is on), but its savepoints go with it: releasing or restoring the one of the request then
    /// fails, and the transaction is over. With autocommit off, statements that still ran after that point are in a new
    /// transaction, which is rolled back, instead of being committed one by one. The driver's reset turns it on again before
    /// the connection is reused.
    /// </remarks>
    private static readonly TransactionDialect Transactions = new(
        StateQuery: "SELECT 1",
        Setup: "SET SESSION autocommit = 0",
        Release: "RELEASE SAVEPOINT doorman_run",
        BeforeRequest: PrepareRequestAsync);

    /// <summary>MySQL commits before and after nearly every DDL statement, even one that fails.</summary>
    public bool DdlCommits => true;

    /// <inheritdoc />
    public async Task<IDatabaseTransaction> BeginTransactionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        await ManualTransaction.BeginAsync(
            await OpenAsync(profile, password, readOnly: false, cancellationToken), Dialect, Transactions, cancellationToken);

    /// <summary>
    /// The connection lives through many requests: each one starts with the sql_mode the analyzer assumes, whatever the
    /// earlier ones ran, and never writes to a table whose changes could not be undone.
    /// </summary>
    private static async Task PrepareRequestAsync(
        DbConnection connection, DbTransaction transaction, ExecutionRequest request, CancellationToken cancellationToken)
    {
        await ExecuteSetupAsync(connection, transaction, SessionStatement, ConnectTimeoutSeconds, cancellationToken);
        await RequireTransactionalTargetsAsync(connection, transaction, request, cancellationToken);
    }

    /// <summary>
    /// True when a commit failed because it was interrupted (its timeout, a KILL QUERY): the connection still answers, but
    /// whether the commit had already taken effect is not known.
    /// </summary>
    internal static bool IsInterrupted(Exception exception) =>
        exception is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryInterrupted };
}
