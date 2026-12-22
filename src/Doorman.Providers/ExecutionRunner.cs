using System.Data.Common;
using System.Diagnostics;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Runs the statements of one request inside one transaction. Shared by every provider.</summary>
internal static class ExecutionRunner
{
    /// <summary>Largest <see cref="ExecutionRequest.SampleRows"/> a provider accepts.</summary>
    public const int MaxSampleRows = 100;

    /// <summary>Rejects requests a provider must never run. Called before any connection is opened.</summary>
    public static void Validate(ExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SampleRows is < 0 or > MaxSampleRows)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), $"SampleRows must be between 0 and {MaxSampleRows}.");
        }

        foreach (var name in request.Parameters.Keys)
        {
            if (!IsParameterName(name))
            {
                throw new ArgumentException("A parameter name must be a plain identifier.", nameof(request));
            }
        }

        if (request.Statements.Count == 0)
        {
            throw new ArgumentException("The request contains no statements.", nameof(request));
        }

        if (request.MaxRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxRows must be at least 1.");
        }

        if (request.TimeoutSeconds < 0 || request.MaxAffectedRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Timeout and affected-rows limit cannot be negative.");
        }

        for (var index = 0; index < request.Statements.Count; index++)
        {
            var kind = request.Statements[index].Kind;
            if (kind is StatementKind.TransactionControl or StatementKind.Other)
            {
                throw new ArgumentException(
                    $"Statement {index} has kind {kind}, which providers never execute.", nameof(request));
            }
        }
    }

    private static bool IsParameterName(string name) =>
        name.Length is > 0 and <= 128
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>True for the statements whose affected rows count toward the limit.</summary>
    public static bool CountsAsAffected(StatementKind kind) =>
        kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge;

    /// <summary>
    /// Runs every statement in order inside a transaction. Read-only requests are always rolled back;
    /// other requests are committed only when every statement succeeded and the affected-rows limit held.
    /// </summary>
    public static async Task<ExecutionResult> RunAsync(
        DbConnection connection, ExecutionRequest request, ExecutionDialect dialect, CancellationToken ct)
    {
        await using DbTransaction transaction = await connection.BeginTransactionAsync(ct);
        IReadOnlyList<StatementResult> results;
        var committed = false;

        try
        {
            results = await RunStatementsAsync(connection, transaction, request, dialect, ct);

            if (!request.ReadOnly)
            {
                await transaction.CommitAsync(ct);
                committed = true;
            }
        }
        catch (Exception)
        {
            await TryRollbackAsync(transaction);
            throw;
        }

        if (request.ReadOnly)
        {
            await TryRollbackAsync(transaction);
        }

        return new ExecutionResult { Statements = results, Committed = committed };
    }

    /// <summary>Rejects requests that cannot be previewed: anything but INSERT/UPDATE/DELETE/MERGE. Called before any connection is opened.</summary>
    public static void ValidateWriteOnly(ExecutionRequest request)
    {
        Validate(request);

        if (request.ReadOnly)
        {
            throw new ArgumentException("A write preview cannot be read-only.", nameof(request));
        }

        for (var index = 0; index < request.Statements.Count; index++)
        {
            var kind = request.Statements[index].Kind;
            if (!CountsAsAffected(kind))
            {
                throw new ArgumentException(
                    $"Statement {index} has kind {kind}; a write preview accepts only INSERT, UPDATE, DELETE and MERGE.",
                    nameof(request));
            }
        }
    }

    /// <summary>
    /// Runs the statements in one transaction, then hands the result to <paramref name="confirm"/> while the
    /// transaction is still open (its locks stay held). Commits only when it returns true; rolls back when it
    /// returns false and on any exception, including cancellation and an exceeded affected-rows limit (which
    /// is raised before <paramref name="confirm"/> is called). The token governs the statements, the wait inside
    /// <paramref name="confirm"/> and the commit; no command-level cancellation registration is alive while waiting.
    /// </summary>
    public static async Task<ExecutionResult> RunWithConfirmationAsync(
        DbConnection connection,
        ExecutionRequest request,
        ExecutionDialect dialect,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(confirm);

        await using DbTransaction transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            var results = await RunStatementsAsync(connection, transaction, request, dialect, ct);
            var executed = new ExecutionResult { Statements = results };

            if (!await confirm(executed, ct))
            {
                await TryRollbackAsync(transaction);
                return executed;
            }

            await transaction.CommitAsync(ct);
            return executed with { Committed = true };
        }
        catch (Exception)
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    /// <summary>
    /// The statement loop, inside a transaction the caller ends. <paramref name="beforeEach"/> is called before every statement
    /// (<see cref="ManualTransaction"/> stops there when the transaction is gone).
    /// </summary>
    internal static async Task<IReadOnlyList<StatementResult>> RunStatementsAsync(
        DbConnection connection,
        DbTransaction transaction,
        ExecutionRequest request,
        ExecutionDialect dialect,
        CancellationToken ct,
        Action? beforeEach = null)
    {
        var results = new List<StatementResult>(request.Statements.Count);

        if (request.ReadOnly && dialect.ReadOnlyStatement is not null)
        {
            await ExecuteSetupAsync(connection, transaction, dialect.ReadOnlyStatement, request.TimeoutSeconds, ct);
        }

        long totalAffected = 0;
        for (var index = 0; index < request.Statements.Count; index++)
        {
            beforeEach?.Invoke();
            var statement = request.Statements[index];
            StatementResult result;
            try
            {
                result = await RunStatementAsync(connection, transaction, request, index, dialect, ct);
            }
            catch (DbException ex) when (DatabaseErrorData.Annotate(ex, index))
            {
                // Never reached: Annotate only records where the error happened and returns false.
                throw;
            }

            results.Add(result);

            if (!request.ReadOnly && CountsAsAffected(statement.Kind) && result.AffectedRows is { } affected)
            {
                totalAffected += affected;
                if (totalAffected > request.MaxAffectedRows)
                {
                    throw new AffectedRowsLimitExceededException(
                        request.MaxAffectedRows, (int)Math.Min(totalAffected, int.MaxValue));
                }
            }
        }

        return results;
    }

    /// <summary>Rolls back and swallows rollback failures: the original error is the one that matters.</summary>
    public static async Task TryRollbackAsync(DbTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // The connection is discarded by the caller's disposal; nothing else can be done here.
        }
    }

    private static void CancelQuietly(DbCommand command)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception)
        {
            // Best effort: the reader is closed right after anyway.
        }
    }

    private static async Task ExecuteSetupAsync(
        DbConnection connection, DbTransaction transaction, string text, int timeoutSeconds, CancellationToken ct)
    {
        using DbCommand command = DbCommands.Create(connection, text, timeoutSeconds, transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<StatementResult> RunStatementAsync(
        DbConnection connection,
        DbTransaction transaction,
        ExecutionRequest request,
        int index,
        ExecutionDialect dialect,
        CancellationToken ct)
    {
        var statement = request.Statements[index];
        if (!request.ReadOnly
            && request.SampleRows > 0
            && dialect.Sampler is { } sampler
            && statement.Kind is StatementKind.Update or StatementKind.Delete)
        {
            var context = new WriteSampleContext(connection, transaction, request, index, dialect.ReadCell, ct);
            return await sampler.RunAsync(context, () => RunNonQueryAsync(connection, transaction, request, index, ct));
        }

        var stopwatch = Stopwatch.StartNew();
        using DbCommand command = DbCommands.Create(connection, statement.Text, request.TimeoutSeconds, transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        DbCommands.BindParameters(command, statement.Text, request.Parameters);

        if (statement.Kind == StatementKind.Select
            || (!dialect.ProcedureResultSets && statement.Kind == StatementKind.Execute && IsQuery(statement.Text)))
        {
            using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            var rows = await ResultReader.ReadAsync(reader, request.MaxRows, dialect.ReadCell, ct);
            if (rows.Truncated && dialect.CancelTruncatedReads)
            {
                // Without this, disposing a SqlDataReader drains every remaining row from the server.
                CancelQuietly(command);
            }

            return new StatementResult
            {
                Index = index,
                Kind = statement.Kind,
                Result = rows,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        if (dialect.ProcedureResultSets && statement.Kind is StatementKind.Execute or StatementKind.ProceduralBlock)
        {
            using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            QueryResult? captured = null;
            do
            {
                if (captured is null && reader.FieldCount > 0)
                {
                    captured = await ResultReader.ReadAsync(reader, request.MaxRows, dialect.ReadCell, ct);
                }
            }
            while (await reader.NextResultAsync(ct));

            // RecordsAffected is final once every result set has been consumed.
            int? affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : null;
            return new StatementResult
            {
                Index = index,
                Kind = statement.Kind,
                Result = captured,
                AffectedRows = affected,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var rowCount = await command.ExecuteNonQueryAsync(ct);
        int? rows2 = rowCount >= 0 ? rowCount : null;
        return new StatementResult
        {
            Index = index,
            Kind = statement.Kind,
            AffectedRows = rows2,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }

    /// <summary>The text starts with SELECT or WITH, after blanks and comments.</summary>
    internal static bool IsQuery(string sql)
    {
        int i = 0;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
            }
            else if (string.CompareOrdinal(sql, i, "--", 0, 2) == 0)
            {
                int eol = sql.IndexOf('\n', i);
                i = eol < 0 ? sql.Length : eol + 1;
            }
            else if (string.CompareOrdinal(sql, i, "/*", 0, 2) == 0)
            {
                int close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + 2;
            }
            else
            {
                break;
            }
        }

        int start = i;
        while (i < sql.Length && char.IsAsciiLetter(sql[i]))
        {
            i++;
        }

        var word = sql.AsSpan(start, i - start);
        return word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) || word.Equals("WITH", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs one write statement with ExecuteNonQuery, as above: the count only. A sampler's plain path.</summary>
    private static async Task<StatementResult> RunNonQueryAsync(
        DbConnection connection,
        DbTransaction transaction,
        ExecutionRequest request,
        int index,
        CancellationToken ct)
    {
        var statement = request.Statements[index];
        var stopwatch = Stopwatch.StartNew();
        using DbCommand command = DbCommands.Create(connection, statement.Text, request.TimeoutSeconds, transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        DbCommands.BindParameters(command, statement.Text, request.Parameters);

        var rowCount = await command.ExecuteNonQueryAsync(ct);
        return new StatementResult
        {
            Index = index,
            Kind = statement.Kind,
            AffectedRows = rowCount >= 0 ? rowCount : null,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }
}
