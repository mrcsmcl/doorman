using System.Data;
using System.Data.Common;
using System.Globalization;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// A transaction kept open between requests, shared by every provider (<see cref="TransactionDialect"/> holds what differs).
/// Each request runs after a savepoint: when it fails, is cancelled or is refused, only that request is undone. After every
/// request the engine is asked whether the transaction is still there, because a procedure can end it and an error can doom
/// it. When its state cannot be known, everything is rolled back and the connection closed: a transaction is never left
/// half-known, and never committed by anything but <see cref="CommitAsync"/>. Never logs SQL or values.
/// </summary>
internal sealed class ManualTransaction : IDatabaseTransaction
{
    /// <summary>Timeout of the small statements around a request (savepoint, state...), in seconds.</summary>
    private const int ControlTimeoutSeconds = 15;

    /// <summary>Timeout of undoing one request, in seconds: it may have changed many rows.</summary>
    private const int RestoreTimeoutSeconds = 120;

    /// <summary>Longest wait for a rollback; the connection is then abandoned and the server rolls back by itself.</summary>
    private static readonly TimeSpan RollbackLimit = TimeSpan.FromSeconds(120);

    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private readonly ExecutionDialect _dialect;
    private readonly TransactionDialect _statements;

    private ManualTransaction(
        DbConnection connection, DbTransaction transaction, ExecutionDialect dialect, TransactionDialect statements)
    {
        _connection = connection;
        _transaction = transaction;
        _dialect = dialect;
        _statements = statements;
    }

    /// <inheritdoc />
    public bool IsOpen { get; private set; } = true;

    /// <inheritdoc />
    public bool WasRestarted { get; private set; }

    /// <summary>Starts the transaction on an open connection, which it owns from here on (closed on failure too).</summary>
    public static async Task<ManualTransaction> BeginAsync(
        DbConnection connection, ExecutionDialect dialect, TransactionDialect statements, CancellationToken ct)
    {
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            var manual = new ManualTransaction(connection, transaction, dialect, statements);
            if (statements.Setup is { } setup)
            {
                await manual.RunAsync(setup, ControlTimeoutSeconds);
            }

            return manual;
        }
        catch
        {
            // Closing rolls back whatever was started.
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DatabaseTransactionRun> ExecuteAsync(
        ExecutionRequest request, Func<ExecutionResult, bool>? accept, CancellationToken cancellationToken)
    {
        ExecutionRunner.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsOpen)
        {
            throw new InvalidOperationException("The transaction takes no more statements.");
        }

        WasRestarted = false;
        string? before;
        try
        {
            // Without the caller's token: a cancel between requests must not cost the earlier ones.
            before = await IdentityAsync();
            await RunAsync(_statements.Savepoint, ControlTimeoutSeconds);
        }
        catch (Exception)
        {
            await EndAsync();
            throw;
        }

        ExecutionResult executed;
        try
        {
            // Never read-only here: SET TRANSACTION READ ONLY would hit the open transaction.
            var writable = request with { ReadOnly = false };
            if (_statements.BeforeRequest is { } prepare)
            {
                await prepare(_connection, _transaction, writable, cancellationToken);
            }

            var results = await ExecutionRunner.RunStatementsAsync(
                _connection, _transaction, writable, _dialect, cancellationToken, ThrowIfEnded);
            executed = new ExecutionResult { Statements = results };
        }
        catch (Exception)
        {
            await RefreshAsync(before);
            if (IsOpen)
            {
                await RestoreAsync();
            }

            throw;
        }

        if (!await RefreshAsync(before))
        {
            await EndAsync();
        }

        if (!IsOpen)
        {
            return new DatabaseTransactionRun(executed, Accepted: accept is null);
        }

        if (accept is not null && !accept(executed))
        {
            await RestoreAsync();
            return new DatabaseTransactionRun(executed, Accepted: false);
        }

        if (_statements.Release is { } release)
        {
            try
            {
                await RunAsync(release, ControlTimeoutSeconds);
            }
            catch (Exception)
            {
                // The mark went with the transaction (code that committed, in MySQL), or the connection is gone.
                await EndAsync();
                return new DatabaseTransactionRun(executed, Accepted: accept is null);
            }
        }

        return new DatabaseTransactionRun(executed, Accepted: true);
    }

    /// <inheritdoc />
    public async Task CommitAsync()
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("The transaction cannot be committed.");
        }

        if (!IsAlive())
        {
            await EndAsync();
            throw new DatabaseTransactionEndedException();
        }

        if (_statements.BeforeCommit is { } first)
        {
            try
            {
                await RunAsync(first, ControlTimeoutSeconds);
            }
            catch (Exception)
            {
                // Nothing was committed yet.
                await EndAsync();
                throw;
            }
        }

        try
        {
            await _transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The server refused (a deferred constraint, for instance) when it still answers; otherwise nobody can tell.
            var answered = !IsTimeout(ex) && await AnswersAsync();
            await EndAsync();
            if (answered)
            {
                throw;
            }

            throw new CommitOutcomeUnknownException(ex);
        }

        IsOpen = false;
        await CloseAsync();
    }

    /// <inheritdoc />
    public Task RollbackAsync() => EndAsync();

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await EndAsync();

    /// <summary>
    /// True while the driver still holds the transaction. SqlClient drops it as soon as the server says it ended, and would
    /// then run the next command outside any transaction.
    /// </summary>
    private bool IsAlive()
    {
        try
        {
            return _connection.State == ConnectionState.Open && _transaction.Connection is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ThrowIfEnded()
    {
        if (!IsAlive())
        {
            throw new DatabaseTransactionEndedException();
        }
    }

    /// <summary>
    /// Brings <see cref="IsOpen"/> and <see cref="WasRestarted"/> up to date after a request. False when the database did not
    /// answer: the connection is gone or, in PostgreSQL after an error, the savepoint must be restored first.
    /// </summary>
    private async Task<bool> RefreshAsync(string? identityBefore)
    {
        if (!IsAlive())
        {
            await EndAsync();
            return true;
        }

        int state;
        string? identity;
        try
        {
            state = Convert.ToInt32(await ScalarAsync(_statements.StateQuery), CultureInfo.InvariantCulture);
            identity = await IdentityAsync();
        }
        catch (Exception)
        {
            return false;
        }

        if (state <= 0 || (identityBefore is not null && identity is null))
        {
            await EndAsync();
        }
        else
        {
            WasRestarted = identityBefore is not null && identity != identityBefore;
        }

        return true;
    }

    /// <summary>Undoes the current request; when that fails, everything.</summary>
    private async Task RestoreAsync()
    {
        try
        {
            await RunAsync(_statements.Restore, RestoreTimeoutSeconds);
            if (_statements.Release is { } release)
            {
                await RunAsync(release, ControlTimeoutSeconds);
            }
        }
        catch (Exception)
        {
            await EndAsync();
        }
    }

    /// <summary>Rolls back whatever is open and closes the connection. Never throws.</summary>
    private async Task EndAsync()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;

        // On the pool: some drivers do this synchronously, and a dead network can hold it for minutes.
        var rollback = Task.Run(async () =>
        {
            await ExecutionRunner.TryRollbackAsync(_transaction);
            await CloseAsync();
        });
        try
        {
            await rollback.WaitAsync(RollbackLimit);
        }
        catch (TimeoutException)
        {
            // The connection closes when the driver gives up; the server rolls back then at the latest.
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            await _transaction.DisposeAsync();
        }
        catch (Exception)
        {
            // Closing the connection is what matters.
        }

        try
        {
            await _connection.DisposeAsync();
        }
        catch (Exception)
        {
            // Already broken.
        }
    }

    private async Task<bool> AnswersAsync()
    {
        try
        {
            await ScalarAsync(_statements.StateQuery);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsTimeout(Exception exception) =>
        exception is TimeoutException
        || exception.InnerException is TimeoutException
        || exception is Microsoft.Data.SqlClient.SqlException { Number: -2 }
        || MySqlProvider.IsInterrupted(exception);

    private async Task<string?> IdentityAsync() =>
        _statements.IdentityQuery is { } query && await ScalarAsync(query) is { } value and not DBNull
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : null;

    private async Task RunAsync(string text, int timeoutSeconds)
    {
        using DbCommand command = Create(text, timeoutSeconds);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task<object?> ScalarAsync(string text)
    {
        using DbCommand command = Create(text, ControlTimeoutSeconds);
        return await command.ExecuteScalarAsync(CancellationToken.None);
    }

    private DbCommand Create(string text, int timeoutSeconds) =>
        DbCommands.Create(_connection, text, timeoutSeconds, IsAlive() ? _transaction : null);
}
