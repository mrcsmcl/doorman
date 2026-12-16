using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>EXPLAIN (FORMAT TEXT) for the plan; EXPLAIN (FORMAT JSON) for the row estimate.</summary>
public sealed partial class PostgreSqlProvider
{
    /// <summary>
    /// Plans the statement with EXPLAIN (FORMAT TEXT), without ANALYZE, so it is never run, inside a read-only
    /// transaction that is rolled back.
    /// </summary>
    /// <inheritdoc />
    public async Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (timeoutSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout cannot be negative.");
        }

        var lines = await ExplainLinesAsync(
            profile, password, "EXPLAIN (FORMAT TEXT) " + statement.Text, timeoutSeconds, cancellationToken);
        return PlanResult.FromLines(lines);
    }

    /// <summary>
    /// "Plan Rows" of the top node of EXPLAIN (FORMAT JSON), in a read-only transaction that is rolled back (a plan
    /// of a write does not run it). Null for statements PostgreSQL does not plan (DDL, DO, CALL, code).
    /// </summary>
    /// <inheritdoc />
    public async Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (timeoutSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout cannot be negative.");
        }

        if (statement.Kind is not (StatementKind.Select or StatementKind.Insert or StatementKind.Update
            or StatementKind.Delete or StatementKind.Merge))
        {
            return null;
        }

        var lines = await ExplainLinesAsync(
            profile, password, "EXPLAIN (FORMAT JSON) " + statement.Text, timeoutSeconds, cancellationToken);
        return ParsePlanRows(string.Concat(lines));
    }

    /// <summary>
    /// The "Plan Rows" of the top node of an EXPLAIN (FORMAT JSON) document; null when absent. A write's top node
    /// (ModifyTable) returns no rows, so its estimate is the one of the node that feeds it: the rows to change.
    /// </summary>
    internal static long? ParsePlanRows(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0
                || root[0].ValueKind != JsonValueKind.Object
                || !root[0].TryGetProperty("Plan", out var plan))
            {
                return null;
            }

            if (plan.TryGetProperty("Node Type", out var nodeType) && nodeType.ValueKind == JsonValueKind.String
                && nodeType.GetString() == "ModifyTable"
                && plan.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array
                && children.GetArrayLength() > 0 && children[0].ValueKind == JsonValueKind.Object)
            {
                plan = children[0];
            }

            if (!plan.TryGetProperty("Plan Rows", out var rows) || rows.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            var value = rows.GetDouble();
            if (!double.IsFinite(value) || value < 0)
            {
                return null;
            }

            return value >= long.MaxValue ? long.MaxValue : (long)Math.Round(value, MidpointRounding.AwayFromZero);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<List<string>> ExplainLinesAsync(
        ConnectionProfile profile, string? password, string text, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ExecuteSetupAsync(connection, transaction, "SET TRANSACTION READ ONLY", timeoutSeconds, cancellationToken);

            var lines = new List<string>();
            using DbCommand command = DbCommands.Create(connection, text, timeoutSeconds, transaction);
            using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
            using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(reader.IsDBNull(0)
                    ? string.Empty
                    : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
            }

            return lines;
        }
        finally
        {
            await ExecutionRunner.TryRollbackAsync(transaction);
        }
    }
}
