using System.Globalization;
using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>SQLite implementation of <see cref="IHistoryRepository"/> over the <c>history</c> table.</summary>
/// <remarks>
/// Statistics use the half-open range [since, until): every count, the average and each hourly bucket apply
/// the same filter, so the buckets add up to <see cref="HistoryStats.Total"/>. Hours are UTC.
/// </remarks>
public sealed class SqliteHistoryRepository : IHistoryRepository
{
    private const string AssistantColumns =
        "assistant_provider, assistant_model, assistant_input_chars, assistant_output_chars, assistant_cost_usd";

    // Calls to the AI assistant are not database requests: they stay out of every number.
    private const string InStats = "origin <> 'Assistant' AND timestamp >= @since AND timestamp < @until";

    private const string ColumnList =
        "id, timestamp, client_id, client_name, connection_id, connection_name, tool, operations, " +
        "encrypted_sql, duration_ms, row_count, affected_rows, outcome, reason, reason_detail, encrypted_error, " +
        "estimated_rows, via_grant, origin, " + AssistantColumns;

    private const string InsertSql = $"""
        INSERT INTO history (timestamp, client_id, client_name, connection_id, connection_name, tool, operations,
            encrypted_sql, duration_ms, row_count, affected_rows, outcome, reason, reason_detail, encrypted_error,
            estimated_rows, via_grant, origin, {AssistantColumns})
        VALUES (@timestamp, @clientId, @clientName, @connectionId, @connectionName, @tool, @operations,
            @encryptedSql, @durationMs, @rowCount, @affectedRows, @outcome, @reason, @reasonDetail,
            @encryptedError, @estimatedRows, @viaGrant, @origin,
            @assistantProvider, @assistantModel, @assistantInputChars, @assistantOutputChars, @assistantCostUsd)
        """;

    // Same columns as ColumnList, but the encrypted SQL and error are never read: the slowest list needs only
    // who, what and how long.
    private const string SlowestColumnList =
        "id, timestamp, client_id, client_name, connection_id, connection_name, tool, operations, " +
        "NULL, duration_ms, row_count, affected_rows, outcome, reason, reason_detail, NULL, " +
        "estimated_rows, via_grant, origin, " + AssistantColumns;

    private const int SlowestCount = 5;

    private const string HourKeyFormat = "yyyy-MM-dd'T'HH";

    private readonly DoormanDatabase _database;

    /// <summary>Creates a repository over an initialized database.</summary>
    public SqliteHistoryRepository(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public event EventHandler<HistoryEntry>? Added;

    /// <inheritdoc />
    public long Add(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        long id;
        using (var connection = _database.OpenConnection())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = InsertSql;
                command
                    .WithParameter("@timestamp", SqliteValues.FormatTimestamp(entry.Timestamp))
                    .WithParameter("@clientId", entry.ClientId is { } clientId ? SqliteValues.FormatGuid(clientId) : null)
                    .WithParameter("@clientName", entry.ClientName)
                    .WithParameter("@connectionId", entry.ConnectionId is { } connectionId ? SqliteValues.FormatGuid(connectionId) : null)
                    .WithParameter("@connectionName", entry.ConnectionName)
                    .WithParameter("@tool", entry.Tool)
                    .WithParameter("@operations", entry.Operations)
                    .WithParameter("@encryptedSql", entry.EncryptedSql)
                    .WithParameter("@durationMs", entry.DurationMs)
                    .WithParameter("@rowCount", entry.RowCount)
                    .WithParameter("@affectedRows", entry.AffectedRows)
                    .WithParameter("@outcome", SqliteValues.FormatEnum(entry.Outcome))
                    .WithParameter("@reason", entry.Reason is { } reason ? SqliteValues.FormatEnum(reason) : null)
                    .WithParameter("@reasonDetail", entry.ReasonDetail)
                    .WithParameter("@encryptedError", entry.EncryptedError)
                    .WithParameter("@estimatedRows", entry.EstimatedRows)
                    .WithParameter("@viaGrant", SqliteValues.FormatBool(entry.ViaGrant))
                    .WithParameter("@origin", SqliteValues.FormatEnum(entry.Origin))
                    .WithParameter("@assistantProvider", entry.Assistant is { } usage ? SqliteValues.FormatEnum(usage.Provider) : null)
                    .WithParameter("@assistantModel", entry.Assistant?.Model)
                    .WithParameter("@assistantInputChars", entry.Assistant?.InputChars)
                    .WithParameter("@assistantOutputChars", entry.Assistant?.OutputChars)
                    .WithParameter("@assistantCostUsd", entry.Assistant?.EstimatedCostUsd is { } cost ? (double)cost : null);
                command.ExecuteNonQuery();
            }

            id = SqliteValues.LastInsertRowId(connection);
        }

        Added?.Invoke(this, entry with { Id = id });
        return id;
    }

    /// <inheritdoc />
    public HistoryPage Query(HistoryFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var clauses = new List<string>();
        var parameters = new List<KeyValuePair<string, object?>>();

        if (filter.From is { } from)
        {
            clauses.Add("timestamp >= @from");
            parameters.Add(new("@from", SqliteValues.FormatTimestamp(from)));
        }

        if (filter.To is { } to)
        {
            clauses.Add("timestamp < @to");
            parameters.Add(new("@to", SqliteValues.FormatTimestamp(to)));
        }

        if (filter.ConnectionId is { } connectionId)
        {
            clauses.Add("connection_id = @connectionId");
            parameters.Add(new("@connectionId", SqliteValues.FormatGuid(connectionId)));
        }

        if (filter.ClientId is { } clientId)
        {
            clauses.Add("client_id = @clientId");
            parameters.Add(new("@clientId", SqliteValues.FormatGuid(clientId)));
        }

        if (filter.Outcome is { } outcome)
        {
            clauses.Add("outcome = @outcome");
            parameters.Add(new("@outcome", SqliteValues.FormatEnum(outcome)));
        }

        var where = clauses.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", clauses);

        using var connection = _database.OpenConnection();

        int totalCount;
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM history" + where;
            BindAll(count, parameters);
            totalCount = (int)(long)count.ExecuteScalar()!;
        }

        List<HistoryEntry> items;
        using (var page = connection.CreateCommand())
        {
            page.CommandText = $"SELECT {ColumnList} FROM history{where} ORDER BY id DESC LIMIT @take OFFSET @skip";
            BindAll(page, parameters);
            page.WithParameter("@take", Math.Max(0, filter.Take));
            page.WithParameter("@skip", Math.Max(0, filter.Skip));
            items = ReadAll(page);
        }

        return new HistoryPage(items, totalCount);
    }

    /// <inheritdoc />
    public HistoryStats GetStats(DateTimeOffset since, DateTimeOffset until)
    {
        var from = SqliteValues.FormatTimestamp(since);
        var to = SqliteValues.FormatTimestamp(until);
        var executed = nameof(RequestOutcome.Executed);

        using var connection = _database.OpenConnection();

        var outcomeCounts = new Dictionary<string, int>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"SELECT outcome, COUNT(*) FROM history WHERE {InStats} GROUP BY outcome";
            command.WithParameter("@since", from).WithParameter("@until", to);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                outcomeCounts[reader.GetString(0)] = (int)reader.GetInt64(1);
            }
        }

        double average;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"SELECT AVG(duration_ms) FROM history WHERE outcome = @executed AND {InStats}";
            command.WithParameter("@executed", executed).WithParameter("@since", from).WithParameter("@until", to);
            var value = command.ExecuteScalar();
            average = value is null or DBNull ? 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        // Hour key ("yyyy-MM-ddTHH") taken from the stored text, mapped to (executed, not executed) counts.
        var hourly = new Dictionary<string, (int Executed, int NotExecuted)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT substr(timestamp, 1, 13), outcome, COUNT(*) FROM history " +
                $"WHERE {InStats} GROUP BY substr(timestamp, 1, 13), outcome";
            command.WithParameter("@since", from).WithParameter("@until", to);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var hour = reader.GetString(0);
                var count = (int)reader.GetInt64(2);
                var (executedCount, notExecutedCount) = hourly.GetValueOrDefault(hour);
                hourly[hour] = reader.GetString(1) == executed
                    ? (executedCount + count, notExecutedCount)
                    : (executedCount, notExecutedCount + count);
            }
        }

        // Blocked requests per client, most first. Bounded by the window and served by ix_history_timestamp.
        var blockedByClient = new Dictionary<string, int>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT client_name, COUNT(*) AS total FROM history " +
                $"WHERE outcome = @blocked AND {InStats} " +
                "GROUP BY client_name ORDER BY total DESC, client_name";
            command.WithParameter("@blocked", nameof(RequestOutcome.Blocked)).WithParameter("@since", from).WithParameter("@until", to);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                blockedByClient[reader.GetString(0)] = (int)reader.GetInt64(1);
            }
        }

        // The slowest executed requests of the window. The timestamp range limits the scan; only SlowestCount rows are kept.
        List<HistoryEntry> slowest;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"SELECT {SlowestColumnList} FROM history " +
                $"WHERE outcome = @executed AND duration_ms IS NOT NULL AND {InStats} " +
                "ORDER BY duration_ms DESC, id DESC LIMIT @take";
            command.WithParameter("@executed", executed).WithParameter("@since", from).WithParameter("@until", to)
                .WithParameter("@take", SlowestCount);
            slowest = ReadAll(command);
        }

        var perHour = new List<HourlyBucket>();
        var firstHour = FloorToHour(since);
        var lastHour = FloorToHour(until);
        for (var hour = firstHour; hour <= lastHour; hour = hour.AddHours(1))
        {
            var key = hour.UtcDateTime.ToString(HourKeyFormat, CultureInfo.InvariantCulture);
            var (executedCount, notExecutedCount) = hourly.GetValueOrDefault(key);
            perHour.Add(new HourlyBucket(hour, executedCount, notExecutedCount));
        }

        outcomeCounts.TryGetValue(executed, out var executedTotal);
        outcomeCounts.TryGetValue(nameof(RequestOutcome.Blocked), out var blocked);
        outcomeCounts.TryGetValue(nameof(RequestOutcome.Denied), out var denied);
        outcomeCounts.TryGetValue(nameof(RequestOutcome.Failed), out var failed);
        outcomeCounts.TryGetValue(nameof(RequestOutcome.Cancelled), out var cancelled);

        return new HistoryStats
        {
            Total = outcomeCounts.Values.Sum(),
            Executed = executedTotal,
            Blocked = blocked,
            Denied = denied,
            Failed = failed,
            Cancelled = cancelled,
            AverageDurationMs = average,
            PerHour = perHour,
            SlowestToday = slowest,
            BlockedByClient = blockedByClient,
        };
    }

    /// <inheritdoc />
    public int PurgeOlderThan(DateTimeOffset cutoff)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM history WHERE timestamp < @cutoff";
        command.WithParameter("@cutoff", SqliteValues.FormatTimestamp(cutoff));
        return command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public void Clear()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM history";
        command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public void ClearEncryptedContent()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE history SET encrypted_sql = NULL, encrypted_error = NULL";
        command.ExecuteNonQuery();
    }

    private static DateTimeOffset FloorToHour(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private static void BindAll(SqliteCommand command, IEnumerable<KeyValuePair<string, object?>> parameters)
    {
        foreach (var parameter in parameters)
        {
            command.WithParameter(parameter.Key, parameter.Value);
        }
    }

    private static List<HistoryEntry> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var entries = new List<HistoryEntry>();
        while (reader.Read())
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    private static HistoryEntry ReadEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Timestamp = SqliteValues.ParseTimestamp(reader.GetString(1)),
        ClientId = reader.GetGuidOrNull(2),
        ClientName = reader.GetString(3),
        ConnectionId = reader.GetGuidOrNull(4),
        ConnectionName = reader.GetStringOrNull(5),
        Tool = reader.GetString(6),
        Operations = reader.GetString(7),
        EncryptedSql = reader.GetBytesOrNull(8),
        DurationMs = reader.GetInt64OrNull(9),
        RowCount = reader.GetInt32OrNull(10),
        AffectedRows = reader.GetInt32OrNull(11),
        Outcome = SqliteValues.ParseEnum<RequestOutcome>(reader.GetString(12)),
        Reason = reader.GetEnumOrNull<BlockReason>(13),
        ReasonDetail = reader.GetStringOrNull(14),
        EncryptedError = reader.GetBytesOrNull(15),
        EstimatedRows = reader.GetInt64OrNull(16),
        ViaGrant = reader.GetInt64(17) != 0,
        Origin = SqliteValues.ParseEnum<RequestOrigin>(reader.GetString(18)),
        Assistant = reader.GetEnumOrNull<AssistantProvider>(19) is { } provider
            ? new AssistantUsage(
                provider,
                reader.GetString(20),
                reader.GetInt32(21),
                reader.GetInt32(22),
                reader.IsDBNull(23) ? null : (decimal)reader.GetDouble(23))
            : null,
    };
}
