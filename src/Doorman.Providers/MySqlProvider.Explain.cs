using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers;

/// <summary>EXPLAIN FORMAT=TREE, or the plain EXPLAIN table where the server has no tree (MariaDB, MySQL before 8.0.16).</summary>
public sealed partial class MySqlProvider
{
    /// <summary>What FORMAT=TREE answers for a statement it does not plan as a tree (single-table UPDATE and DELETE).</summary>
    private const string NoTree = "not executable by iterator executor";

    /// <summary>select_type of the rows of plain EXPLAIN that belong to the statement itself, not to a subquery or derived table.</summary>
    private static readonly HashSet<string> MainSelectTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SIMPLE", "PRIMARY", "UNION", "UPDATE", "DELETE", "INSERT", "REPLACE",
    };

    /// <summary>
    /// Plans the statement without running it, inside a transaction that is rolled back: read-only (the session too) except for INSERT, UPDATE
    /// and DELETE, whose tables the server may refuse to open for a plan in a read-only one.
    /// </summary>
    /// <inheritdoc />
    public async Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(profile, password, statement, timeoutSeconds, cancellationToken);
        return PlanResult.FromLines(plan.Tree is { } tree ? SplitDefinition(tree) : FormatTable(plan.Columns, plan.Rows));
    }

    /// <summary>
    /// The estimate of the first node that has one in the tree, or the rows of plain EXPLAIN. Null for statements MySQL does
    /// not plan (DDL, CALL, code).
    /// </summary>
    /// <inheritdoc />
    public async Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.Kind is not (StatementKind.Select or StatementKind.Insert or StatementKind.Update or StatementKind.Delete))
        {
            return null;
        }

        var plan = await PlanAsync(profile, password, statement, timeoutSeconds, cancellationToken);
        return plan.Tree is { } tree ? ParseTreeRows(tree) : ParseTableRows(plan.Columns, plan.Rows);
    }

    /// <summary>"rows=" of the first line of a tree that has an estimate ("(cost=2.5 rows=12)", "rows=1e+6"); null when none has.</summary>
    internal static long? ParseTreeRows(string tree)
    {
        var match = TreeRows().Match(tree);
        return match.Success
            && double.TryParse(match.Groups[1].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var rows)
            ? ToRows(rows)
            : null;
    }

    /// <summary>
    /// The rows of plain EXPLAIN: for each SELECT of the statement (same id) the product of rows * filtered of its tables,
    /// added up. Null when the server gave no number.
    /// </summary>
    internal static long? ParseTableRows(IReadOnlyList<string> columns, IReadOnlyList<string?[]> rows)
    {
        int Column(string name) => columns.ToList().FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        var (id, type, count, filtered) = (Column("id"), Column("select_type"), Column("rows"), Column("filtered"));
        if (id < 0 || type < 0 || count < 0)
        {
            return null;
        }

        var totals = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row[type] is not { } selectType || !MainSelectTypes.Contains(selectType)
                || !double.TryParse(row[count], NumberStyles.Float, CultureInfo.InvariantCulture, out var estimate))
            {
                continue;
            }

            if (filtered >= 0
                && double.TryParse(row[filtered], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
            {
                estimate *= percent / 100;
            }

            var key = row[id] ?? string.Empty;
            totals[key] = totals.TryGetValue(key, out var total) ? total * estimate : estimate;
        }

        if (totals.Count == 0)
        {
            // "SELECT 1", or a condition the optimizer already solved: one row at most.
            var table = Column("table");
            return rows is [var only] && table >= 0 && only[table] is null && only[type] == "SIMPLE" ? 1 : null;
        }

        return ToRows(totals.Values.Sum());
    }

    private static long? ToRows(double rows) =>
        !double.IsFinite(rows) || rows < 0 ? null
        : rows >= long.MaxValue ? long.MaxValue
        : (long)Math.Round(rows, MidpointRounding.AwayFromZero);

    [GeneratedRegex(@"\(cost=[^)]*?\brows=([0-9.]+(?:e[+-]?[0-9]+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TreeRows();

    private static IEnumerable<string> FormatTable(IReadOnlyList<string> columns, IReadOnlyList<string?[]> rows) =>
        rows.Select(row => string.Join(" | ", row.Select(cell => cell ?? "NULL"))).Prepend(string.Join(" | ", columns));

    private sealed record Plan(string? Tree, IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows);

    private async Task<Plan> PlanAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (timeoutSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout cannot be negative.");
        }

        // EXPLAIN has no parameters to bind; Rewrite refuses a @name and a second statement.
        var (text, _) = MySqlStatements.Rewrite(statement.Text, new Dictionary<string, object?>());

        var readOnly = statement.Kind is not (StatementKind.Insert or StatementKind.Update or StatementKind.Delete);
        await using var connection = await OpenAsync(profile, password, readOnly, cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (readOnly)
            {
                await ExecuteSetupAsync(connection, transaction, ReadOnlyStatement, timeoutSeconds, cancellationToken);
            }

            try
            {
                var (_, rows) = await ReadAsync("EXPLAIN FORMAT=TREE " + text);
                if (rows.Count > 0 && rows[0][0] is { } tree && !tree.Contains(NoTree, StringComparison.OrdinalIgnoreCase))
                {
                    return new Plan(tree, [], []);
                }
            }
            catch (MySqlException ex) when (!cancellationToken.IsCancellationRequested
                && ex.ErrorCode is not (MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryInterrupted))
            {
                // No FORMAT=TREE here; an error of the statement itself comes back from the plain EXPLAIN.
            }

            var (columns, table) = await ReadAsync("EXPLAIN " + text);
            return new Plan(null, columns, table);
        }
        finally
        {
            await ExecutionRunner.TryRollbackAsync(transaction);
        }

        async Task<(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows)> ReadAsync(string sql)
        {
            using DbCommand command = DbCommands.Create(connection, sql, timeoutSeconds, transaction);
            using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
            using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            var rows = new List<string?[]>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))
                    .ToArray());
            }

            return (columns, rows);
        }
    }
}
