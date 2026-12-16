using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// PostgreSQL sample, for a single-table UPDATE or DELETE (<see cref="PostgreSqlSampleSql"/>). The statement text is
/// never changed and runs exactly once, as <c>runPlain</c> runs it. Inside the same transaction:
/// <list type="number">
/// <item>The catalog says whether the target is a plain table (no view, foreign or partitioned table, inheritance
/// children or rules) and gives its primary key; then the first rows the statement's condition selects are read,
/// with their key values as text. The condition is evaluated once more by this read.</item>
/// <item>The statement runs.</item>
/// <item>After an UPDATE, the same rows are read again by primary key, in the order of the first read.</item>
/// </list>
/// <para>
/// Why the primary key and not ctid or RETURNING: an UPDATE writes a new version of every row it changes, with a new
/// ctid, so ctids read before cannot find the rows after. RETURNING would change the statement: it needs SELECT on
/// the columns (a refusal fails the statement), sends every changed row to the client within the statement's
/// timeout, and before PostgreSQL 18 returns only the new values, which still need a key to be paired with the rows
/// read before. So an UPDATE samples only a table with a primary key that its SET list does not assign; otherwise,
/// and for any unsupported shape, the preview keeps the count only. A BEFORE trigger that changes the key makes
/// those rows drop out of the after list, as does a row the statement did not change after all.
/// </para>
/// <para>
/// An error aborts the whole PostgreSQL transaction, so each group of reads runs inside a savepoint, and the
/// transaction always goes back to it (even on success: anything a function in the condition wrote is undone too)
/// and releases it. A failed read only drops the sample; a failed return to the savepoint propagates, since the
/// transaction can no longer be trusted. Cancellation propagates as always.
/// </para>
/// </summary>
internal sealed class PostgreSqlWriteSampler : IWriteSampler
{
    private const string Savepoint = "doorman_sample";

    public static PostgreSqlWriteSampler Instance { get; } = new();

    /// <inheritdoc />
    public async Task<StatementResult> RunAsync(WriteSampleContext context, Func<Task<StatementResult>> runPlain)
    {
        var plan = PostgreSqlSampleSql.Plan(context.Statement);
        if (plan is null)
        {
            return await runPlain();
        }

        var first = await InSavepointAsync(context, () => ReadBeforeAsync(context, plan));
        var result = await runPlain();
        if (first is not { } before)
        {
            return result;
        }

        var (keys, columns, beforeRows) = before;
        IReadOnlyList<object?[]> afterRows = [];
        if (plan.HasAfter && beforeRows.Count > 0)
        {
            // Past the limit the runner rolls everything back right away: no need to read anything else.
            if (result.AffectedRows is { } affected && affected > context.Request.MaxAffectedRows)
            {
                return result;
            }

            var after = await InSavepointAsync(context, () => ReadAsync(
                context, plan.AfterQuery(beforeRows.Count, keys), keys.Count, command =>
                {
                    foreach (var row in beforeRows)
                    {
                        foreach (var value in row.Key)
                        {
                            DbCommands.AddParameter(command, string.Empty, value);
                        }
                    }
                }));
            if (after is null || !SameColumns(columns, after.Value.Columns))
            {
                return result;
            }

            // Same order as before; a row whose key changed or that vanished is left out.
            var byKey = new Dictionary<string, object?[]>(StringComparer.Ordinal);
            foreach (var row in after.Value.Rows)
            {
                byKey.TryAdd(KeyText(row.Key), row.Values);
            }

            afterRows = beforeRows
                .Select(row => byKey.GetValueOrDefault(KeyText(row.Key)))
                .OfType<object?[]>()
                .ToArray();
        }

        return result with
        {
            Sample = new PreviewSample
            {
                Columns = columns,
                Before = beforeRows.Select(row => row.Values).ToArray(),
                After = afterRows,
                Truncated = result.AffectedRows is { } count && count > beforeRows.Count,
            },
        };
    }

    /// <summary>
    /// The catalog check and the read before. Null when the table is not a plain one, an UPDATE has no usable key, or
    /// a read fails.
    /// </summary>
    private static async Task<(IReadOnlyList<PostgreSqlKeyColumn> Keys, ColumnInfo[] Columns, List<SampledRow> Rows)?>
        ReadBeforeAsync(WriteSampleContext context, PostgreSqlSamplePlan plan)
    {
        var keys = await ReadTableAsync(context, plan.Target);
        if (keys is null || (plan.HasAfter && (keys.Count == 0 || plan.AssignsAny(keys))))
        {
            return null;
        }

        // A DELETE has no after: its key is not needed.
        IReadOnlyList<PostgreSqlKeyColumn> used = plan.HasAfter ? keys : [];
        var text = plan.BeforeQuery(context.SampleRows, used);
        var rows = await ReadAsync(
            context, text, used.Count, command => DbCommands.BindParameters(command, text, context.Request.Parameters));
        return rows is { } read ? (used, read.Columns, read.Rows) : null;
    }

    /// <summary>The primary key of the target (empty when it has none); null when the target is not a plain table.</summary>
    private static async Task<IReadOnlyList<PostgreSqlKeyColumn>?> ReadTableAsync(WriteSampleContext context, string target)
    {
        var ct = context.CancellationToken;
        using DbCommand command = DbCommands.Create(
            context.Connection, PostgreSqlSamplePlan.TableQuery, context.ReadTimeoutSeconds, context.Transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        DbCommands.AddParameter(command, string.Empty, target);
        using DbDataReader reader = await command.ExecuteReaderAsync(ct);

        var keys = new List<PostgreSqlKeyColumn>();
        var plain = false;
        var any = false;
        while (await reader.ReadAsync(ct))
        {
            any = true;
            plain = !reader.IsDBNull(0) && reader.GetBoolean(0);
            if (!reader.IsDBNull(1) && !reader.IsDBNull(2))
            {
                keys.Add(new PostgreSqlKeyColumn(reader.GetString(1), reader.GetString(2)));
            }
        }

        return any && plain ? keys : null;
    }

    /// <summary>
    /// Runs one sample read: the first <paramref name="keyCount"/> columns are key values as text, the rest are the
    /// table's columns. Null when the read gives no table columns.
    /// </summary>
    private static async Task<(ColumnInfo[] Columns, List<SampledRow> Rows)?> ReadAsync(
        WriteSampleContext context, string text, int keyCount, Action<DbCommand> bind)
    {
        var ct = context.CancellationToken;
        using DbCommand command = DbCommands.Create(context.Connection, text, context.ReadTimeoutSeconds, context.Transaction);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        bind(command);
        using DbDataReader reader = await command.ExecuteReaderAsync(ct);
        var width = reader.FieldCount - keyCount;
        if (width < 1)
        {
            return null;
        }

        var columns = WriteSampler.Columns(reader, keyCount, width);
        var rows = new List<SampledRow>();
        while (rows.Count < context.SampleRows && await reader.ReadAsync(ct))
        {
            var key = new string[keyCount];
            for (var k = 0; k < keyCount; k++)
            {
                key[k] = reader.GetString(k);
            }

            rows.Add(new SampledRow(key, WriteSampler.Row(reader, keyCount, width, context.ReadCell)));
        }

        return (columns, rows);
    }

    /// <summary>
    /// Runs <paramref name="read"/> inside a savepoint, then always rolls back to it and releases it, so the reads
    /// leave nothing behind and a failed read does not abort the transaction. Null when the savepoint cannot be taken
    /// or the read fails for any reason but cancellation, which propagates; a failure to roll back propagates too.
    /// </summary>
    private static async Task<T?> InSavepointAsync<T>(WriteSampleContext context, Func<Task<T?>> read)
        where T : struct
    {
        var ct = context.CancellationToken;
        var transaction = context.Transaction;
        try
        {
            await transaction.SaveAsync(Savepoint, ct);
        }
        catch (DbException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        T? value;
        try
        {
            value = await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            value = null;
        }

        await transaction.RollbackAsync(Savepoint, ct);
        await transaction.ReleaseAsync(Savepoint, ct);
        return value;
    }

    /// <summary>One text for a key: values cannot hold a NUL character in PostgreSQL text.</summary>
    private static string KeyText(string[] key) => string.Join('\0', key);

    private static bool SameColumns(IReadOnlyList<ColumnInfo> first, IReadOnlyList<ColumnInfo> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => pair.First.Name == pair.Second.Name);

    private sealed record SampledRow(string[] Key, object?[] Values);
}
