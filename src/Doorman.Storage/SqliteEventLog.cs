using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>SQLite implementation of <see cref="IEventLog"/> over the <c>events</c> table.</summary>
public sealed class SqliteEventLog : IEventLog
{
    private readonly DoormanDatabase _database;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates an event log. Timestamps come from <paramref name="timeProvider"/> (system clock by default).</summary>
    public SqliteEventLog(DoormanDatabase database, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public event EventHandler<AppEvent>? Added;

    /// <inheritdoc />
    public void Add(AppEventType type, string? subject = null)
    {
        var timestamp = _timeProvider.GetUtcNow();

        long id;
        using (var connection = _database.OpenConnection())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO events (timestamp, type, subject) VALUES (@timestamp, @type, @subject)";
                command
                    .WithParameter("@timestamp", SqliteValues.FormatTimestamp(timestamp))
                    .WithParameter("@type", SqliteValues.FormatEnum(type))
                    .WithParameter("@subject", subject);
                command.ExecuteNonQuery();
            }

            id = SqliteValues.LastInsertRowId(connection);
        }

        Added?.Invoke(this, new AppEvent(id, timestamp, type, subject));
    }

    /// <inheritdoc />
    /// <remarks>The date range is half-open: <paramref name="from"/> inclusive, <paramref name="to"/> exclusive.</remarks>
    public IReadOnlyList<AppEvent> Query(
        DateTimeOffset? from, DateTimeOffset? to, AppEventType? type, int skip, int take)
    {
        var clauses = new List<string>();
        var parameters = new List<KeyValuePair<string, string>>();

        if (from is { } start)
        {
            clauses.Add("timestamp >= @from");
            parameters.Add(new("@from", SqliteValues.FormatTimestamp(start)));
        }

        if (to is { } end)
        {
            clauses.Add("timestamp < @to");
            parameters.Add(new("@to", SqliteValues.FormatTimestamp(end)));
        }

        if (type is { } eventType)
        {
            clauses.Add("type = @type");
            parameters.Add(new("@type", SqliteValues.FormatEnum(eventType)));
        }

        var where = clauses.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", clauses);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, timestamp, type, subject FROM events" + where + " ORDER BY id DESC LIMIT @take OFFSET @skip";
        foreach (var parameter in parameters)
        {
            command.WithParameter(parameter.Key, parameter.Value);
        }

        command.WithParameter("@take", Math.Max(0, take));
        command.WithParameter("@skip", Math.Max(0, skip));

        using var reader = command.ExecuteReader();
        var events = new List<AppEvent>();
        while (reader.Read())
        {
            events.Add(new AppEvent(
                reader.GetInt64(0),
                SqliteValues.ParseTimestamp(reader.GetString(1)),
                SqliteValues.ParseEnum<AppEventType>(reader.GetString(2)),
                reader.GetStringOrNull(3)));
        }

        return events;
    }
}
