using System.Data.Common;
using System.Globalization;
using System.Xml;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>SHOWPLAN_TEXT for the plan; SHOWPLAN_XML for the row estimate.</summary>
public sealed partial class SqlServerProvider
{
    /// <summary>
    /// Turns SHOWPLAN_TEXT on for the connection (its own batch, as the server requires), sends the statement,
    /// which the server plans instead of running, and turns it off again. A login without the SHOWPLAN
    /// permission gets the server's own error, which the gateway reports as a database error.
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

        await using var connection = await OpenAsync(profile, password, cancellationToken);
        await ExecuteSetupAsync(connection, "SET SHOWPLAN_TEXT ON", timeoutSeconds, cancellationToken);
        try
        {
            var resultSets = new List<List<string>>();
            using DbCommand command = DbCommands.Create(connection, statement.Text, timeoutSeconds);
            using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
            using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                var lines = new List<string>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    lines.Add(reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0)) ?? string.Empty);
                }

                resultSets.Add(lines);
            }
            while (await reader.NextResultAsync(cancellationToken));

            // For each statement the server first returns its own text, then the plan rows.
            return PlanResult.FromLines(resultSets.Count > 1 ? resultSets.Skip(1).SelectMany(set => set) : resultSets[0]);
        }
        finally
        {
            await TurnShowplanOffAsync(connection, "SHOWPLAN_TEXT");
        }
    }

    /// <summary>
    /// The row estimate of the statement in its SHOWPLAN_XML plan: like <see cref="ExplainAsync"/>, the server plans
    /// the statement instead of running it. Null when the plan has no estimate.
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

        await using var connection = await OpenAsync(profile, password, cancellationToken);
        try
        {
            // Inside the try: a short timeout may cancel right after the server turned the option on.
            await ExecuteSetupAsync(connection, "SET SHOWPLAN_XML ON", timeoutSeconds, cancellationToken);
            using DbCommand command = DbCommands.Create(connection, statement.Text, timeoutSeconds);
            using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
            using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0)
                ? ParseEstimatedRows(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty)
                : null;
        }
        finally
        {
            await TurnShowplanOffAsync(connection, "SHOWPLAN_XML");
        }
    }

    /// <summary>
    /// StatementEstRows (the estimate of the plan's root) of the first statement of a SHOWPLAN_XML document. A SELECT
    /// without a query (<c>SELECT 1</c>) has no plan and always returns one row. Null when absent or unreadable.
    /// </summary>
    internal static long? ParseEstimatedRows(string xml)
    {
        try
        {
            // The plan echoes the SQL text, which may hold characters XML does not allow.
            using var reader = XmlReader.Create(
                new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CheckCharacters = false });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "StmtSimple")
                {
                    continue;
                }

                if (reader.GetAttribute("StatementEstRows") is not { } text)
                {
                    return reader.GetAttribute("StatementType") == "SELECT WITHOUT QUERY" ? 1 : null;
                }

                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var rows)
                    || !double.IsFinite(rows) || rows < 0)
                {
                    return null;
                }

                return rows >= long.MaxValue ? long.MaxValue : (long)Math.Round(rows, MidpointRounding.AwayFromZero);
            }

            return null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static async Task ExecuteSetupAsync(
        DbConnection connection, string text, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using DbCommand command = DbCommands.Create(connection, text, timeoutSeconds);
        using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The connection goes back to the pool, so the option must not stay on: a pooled connection left with
    /// SHOWPLAN on would plan the next statements instead of running them. When turning it off fails, the pool
    /// is cleared so that connection is never reused. The original error is the one that matters.
    /// </summary>
    private static async Task TurnShowplanOffAsync(DbConnection connection, string option)
    {
        try
        {
            using DbCommand command = DbCommands.Create(connection, $"SET {option} OFF", 15);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            if (connection is Microsoft.Data.SqlClient.SqlConnection sqlConnection)
            {
                Microsoft.Data.SqlClient.SqlConnection.ClearPool(sqlConnection);
            }
        }
    }
}