using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>SHOWPLAN_TEXT for SQL Server.</summary>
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
            await TurnShowplanOffAsync(connection);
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
    private static async Task TurnShowplanOffAsync(DbConnection connection)
    {
        try
        {
            using DbCommand command = DbCommands.Create(connection, "SET SHOWPLAN_TEXT OFF", 15);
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