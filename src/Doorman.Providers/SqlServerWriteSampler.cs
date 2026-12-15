using System.Data.Common;
using System.Diagnostics;
using Doorman.Core;
using Microsoft.Data.SqlClient;

namespace Doorman.Providers;

/// <summary>
/// SQL Server sample: the UPDATE or DELETE runs once, with <c>OUTPUT deleted.*, inserted.*</c> (DELETE:
/// <c>OUTPUT deleted.*</c>) added, and every output row is read so the statement completes; the first rows are kept.
/// The count is the one the server reports for the statement, as without the sample.
/// <para>
/// Count only, without trying, when the session has XACT_ABORT on (any error would doom the transaction) or the
/// target has an enabled trigger (OUTPUT without INTO is refused there). When OUTPUT is tried and the server refuses
/// it before touching a row (a trigger the check could not see through a synonym, view or alias; a computed column
/// OUTPUT cannot carry; no SELECT permission for the output columns; a rewrite the server cannot bind), the
/// transaction goes back to a savepoint taken just before and the statement runs plain. Every other error
/// propagates unchanged.
/// </para>
/// </summary>
internal sealed class SqlServerWriteSampler : IWriteSampler
{
    private const string Savepoint = "doorman_sample";

    /// <summary>
    /// Errors raised while the statement is compiled or its permissions checked, before any row changes: syntax (102,
    /// 156), binding (207, 209, 404, 4104), permission (229, 230), and every refusal of an OUTPUT clause without INTO in
    /// the server's catalog: enabled trigger (334), function with data access (345, 434), remote target (405),
    /// partitioned view (489), computed column with data access or a window function (4186, 4196), stretched table
    /// (14891).
    /// </summary>
    private static readonly HashSet<int> RefusedBeforeRunning =
        [102, 156, 207, 209, 229, 230, 334, 345, 404, 405, 434, 489, 4104, 4186, 4196, 14891];

    /// <summary>XACT_ABORT (bit 16384 of @@OPTIONS) and the enabled DML triggers of the target, in one round trip.</summary>
    private const string CheckText =
        "SELECT CAST(@@OPTIONS & 16384 AS int), " +
        "(SELECT COUNT(*) FROM sys.triggers WHERE parent_id = OBJECT_ID(@doorman_target) AND is_disabled = 0)";

    public static SqlServerWriteSampler Instance { get; } = new();

    /// <inheritdoc />
    public async Task<StatementResult> RunAsync(WriteSampleContext context, Func<Task<StatementResult>> runPlain)
    {
        var plan = SqlServerSampleSql.Plan(context.Statement);
        if (plan is null || !await CanUseOutputAsync(context, plan.Target))
        {
            return await runPlain();
        }

        var ct = context.CancellationToken;
        var transaction = (SqlTransaction)context.Transaction;
        try
        {
            transaction.Save(Savepoint);
        }
        catch (DbException) when (!ct.IsCancellationRequested)
        {
            return await runPlain();
        }

        try
        {
            return await RunWithOutputAsync(context, plan);
        }
        catch (SqlException ex) when (!ct.IsCancellationRequested && RefusedBeforeRunning.Contains(ex.Number))
        {
            if (!TryRollbackToSavepoint(transaction))
            {
                throw;
            }

            return await runPlain();
        }
    }

    /// <summary>
    /// True when OUTPUT may be tried: XACT_ABORT is off and the target (when it resolves to an object) has no enabled
    /// trigger. A failed check is a "no", never an error.
    /// </summary>
    private static async Task<bool> CanUseOutputAsync(WriteSampleContext context, string? target)
    {
        var ct = context.CancellationToken;
        try
        {
            using DbCommand command = DbCommands.Create(
                context.Connection, CheckText, context.ReadTimeoutSeconds, context.Transaction);
            using var registration = DbCommands.CancelOnCancellation(command, ct);
            DbCommands.AddParameter(command, "@doorman_target", (object?)target ?? DBNull.Value);
            using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return false;
            }

            return reader.GetInt32(0) == 0 && reader.GetInt32(1) == 0;
        }
        catch (DbException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<StatementResult> RunWithOutputAsync(WriteSampleContext context, SqlServerSamplePlan plan)
    {
        var ct = context.CancellationToken;
        var request = context.Request;
        var stopwatch = Stopwatch.StartNew();
        using DbCommand command = DbCommands.Create(context.Connection, plan.Text, request.TimeoutSeconds, context.Transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        DbCommands.BindParameters(command, plan.Text, request.Parameters);

        var before = new List<object?[]>();
        var after = new List<object?[]>();
        ColumnInfo[] columns = [];
        long outputRows = 0;
        var keep = false;
        int? affected;

        using (DbDataReader reader = await command.ExecuteReaderAsync(ct))
        {
            // UPDATE: deleted.* then inserted.*, the same columns twice. DELETE: deleted.* only.
            var width = reader.FieldCount;
            var half = plan.HasAfter ? width / 2 : width;
            keep = half > 0 && (!plan.HasAfter || width % 2 == 0);
            if (keep)
            {
                columns = WriteSampler.Columns(reader, 0, half);
            }

            // Every row is read, even past the sample: closing the reader early would cancel the statement midway.
            do
            {
                while (await reader.ReadAsync(ct))
                {
                    outputRows++;
                    if (!keep || before.Count >= context.SampleRows)
                    {
                        continue;
                    }

                    try
                    {
                        before.Add(WriteSampler.Row(reader, 0, half, context.ReadCell));
                        if (plan.HasAfter)
                        {
                            after.Add(WriteSampler.Row(reader, half, half, context.ReadCell));
                        }
                    }
                    catch (Exception ex) when (ex is not DbException && !ct.IsCancellationRequested)
                    {
                        // A value the client cannot read (a CLR type, for instance): no sample, the statement goes on.
                        keep = false;
                    }
                }
            }
            while (await reader.NextResultAsync(ct));

            // Final once every result has been consumed: the statement's count, as ExecuteNonQuery would return it.
            affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : null;
        }

        return new StatementResult
        {
            Index = context.Index,
            Kind = context.Statement.Kind,
            AffectedRows = affected,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            Sample = keep
                ? new PreviewSample { Columns = columns, Before = before, After = after, Truncated = outputRows > before.Count }
                : null,
        };
    }

    /// <summary>Rolls back to the savepoint. False when that is impossible (the transaction was doomed or ended).</summary>
    private static bool TryRollbackToSavepoint(SqlTransaction transaction)
    {
        try
        {
            transaction.Rollback(Savepoint);
            return true;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            return false;
        }
    }
}
