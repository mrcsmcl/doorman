using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// Oracle sample, for a single-table UPDATE or DELETE (<see cref="OracleSampleSql"/>): inside the same transaction,
/// the ROWIDs and values of the first rows the statement's condition selects are read, the statement runs as it
/// always does, and an UPDATE's rows are read again by ROWID. The statement text is never changed; its condition is
/// evaluated once more by the first read. Each read has a short timeout, and any failure of a read (no SELECT
/// privilege, a view without ROWID, a type the client cannot read) only drops the sample: a failed query does not
/// affect an Oracle transaction.
/// </summary>
internal sealed class OracleWriteSampler : IWriteSampler
{
    public static OracleWriteSampler Instance { get; } = new();

    /// <inheritdoc />
    public async Task<StatementResult> RunAsync(WriteSampleContext context, Func<Task<StatementResult>> runPlain)
    {
        var plan = OracleSampleSql.Plan(context.Statement);
        if (plan is null)
        {
            return await runPlain();
        }

        var beforeText = plan.BeforeQuery(context.SampleRows);
        var before = await TryReadAsync(
            context, beforeText, command => DbCommands.BindParameters(command, beforeText, context.Request.Parameters));

        var result = await runPlain();
        if (before is null)
        {
            return result;
        }

        var (columns, beforeRows) = before.Value;
        IReadOnlyList<object?[]> afterRows = [];
        if (plan.HasAfter && beforeRows.Count > 0)
        {
            // Past the limit the runner rolls everything back right away: no need to read anything else.
            if (result.AffectedRows is { } affected && affected > context.Request.MaxAffectedRows)
            {
                return result;
            }

            var after = await TryReadAsync(context, plan.AfterQuery(beforeRows.Count), command =>
            {
                for (var i = 0; i < beforeRows.Count; i++)
                {
                    DbCommands.AddParameter(command, OracleSamplePlan.RowIdParameter + i, beforeRows[i].RowId);
                }
            });
            if (after is null || !SameColumns(columns, after.Value.Columns))
            {
                return result;
            }

            // Same order as before; a row that moved (new ROWID) or vanished is left out.
            var byRowId = new Dictionary<string, object?[]>(StringComparer.Ordinal);
            foreach (var row in after.Value.Rows)
            {
                byRowId.TryAdd(row.RowId, row.Values);
            }

            afterRows = beforeRows
                .Select(row => byRowId.GetValueOrDefault(row.RowId))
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
    /// Runs one sample read: column 0 is the ROWID as text, the rest are the table's columns. Null when it fails for
    /// any reason but cancellation, which propagates.
    /// </summary>
    private static async Task<(ColumnInfo[] Columns, List<SampledRow> Rows)?> TryReadAsync(
        WriteSampleContext context, string text, Action<DbCommand> bind)
    {
        var ct = context.CancellationToken;
        try
        {
            using DbCommand command = DbCommands.Create(context.Connection, text, context.ReadTimeoutSeconds, context.Transaction);
            using var registration = DbCommands.CancelOnCancellation(command, ct);
            bind(command);
            using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            var width = reader.FieldCount - 1;
            if (width < 1)
            {
                return null;
            }

            var columns = WriteSampler.Columns(reader, 1, width);
            var rows = new List<SampledRow>();
            while (rows.Count < context.SampleRows && await reader.ReadAsync(ct))
            {
                rows.Add(new SampledRow(reader.GetString(0), WriteSampler.Row(reader, 1, width, context.ReadCell)));
            }

            return (columns, rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool SameColumns(IReadOnlyList<ColumnInfo> first, IReadOnlyList<ColumnInfo> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => pair.First.Name == pair.Second.Name);

    private sealed record SampledRow(string RowId, object?[] Values);
}
