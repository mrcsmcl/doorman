using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>SQLite implementation of <see cref="IClientRepository"/> over the <c>ai_clients</c> table.</summary>
/// <remarks>
/// On update, <c>last_seen_at</c> is kept as stored: only <see cref="TouchLastSeen"/> changes it.
/// </remarks>
public sealed class SqliteClientRepository : IClientRepository
{
    private const string ColumnList =
        "id, name, kind, token_hash, token_prefix, is_enabled, allowed_connections_json, created_at, last_seen_at, " +
        "read_only, config_targets";

    private const string UpsertSql = """
        INSERT INTO ai_clients (id, name, kind, token_hash, token_prefix, is_enabled, allowed_connections_json,
            created_at, last_seen_at, read_only, config_targets)
        VALUES (@id, @name, @kind, @tokenHash, @tokenPrefix, @isEnabled, @allowedConnections, @createdAt,
            @lastSeenAt, @readOnly, @configTargets)
        ON CONFLICT(id) DO UPDATE SET
            config_targets = excluded.config_targets,
            read_only = excluded.read_only,
            name = excluded.name,
            kind = excluded.kind,
            token_hash = excluded.token_hash,
            token_prefix = excluded.token_prefix,
            is_enabled = excluded.is_enabled,
            allowed_connections_json = excluded.allowed_connections_json,
            created_at = excluded.created_at
        """;

    private readonly DoormanDatabase _database;

    /// <summary>Creates a repository over an initialized database.</summary>
    public SqliteClientRepository(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public IReadOnlyList<AiClient> GetAll()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM ai_clients ORDER BY name COLLATE NOCASE";
        return ReadAll(command);
    }

    /// <inheritdoc />
    public AiClient? GetById(Guid id)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM ai_clients WHERE id = @id";
        command.WithParameter("@id", SqliteValues.FormatGuid(id));
        return ReadAll(command).FirstOrDefault();
    }

    /// <inheritdoc />
    public AiClient? FindByTokenHash(byte[] tokenHash)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM ai_clients WHERE token_hash = @tokenHash";
        command.WithParameter("@tokenHash", tokenHash);
        return ReadAll(command).FirstOrDefault();
    }

    /// <inheritdoc />
    public void Save(AiClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        using (var connection = _database.OpenConnection())
        {
            Upsert(connection, null, client);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raises <see cref="Changed"/> after a bulk change made outside the repository (backup restore).</summary>
    internal void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Insert or update on the given connection, inside <paramref name="transaction"/> when one is given.</summary>
    internal static void Upsert(SqliteConnection connection, SqliteTransaction? transaction, AiClient client)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = UpsertSql;
            command
                .WithParameter("@id", SqliteValues.FormatGuid(client.Id))
                .WithParameter("@name", client.Name)
                .WithParameter("@kind", SqliteValues.FormatEnum(client.Kind))
                .WithParameter("@tokenHash", client.TokenHash)
                .WithParameter("@tokenPrefix", client.TokenPrefix)
                .WithParameter("@isEnabled", SqliteValues.FormatBool(client.IsEnabled))
                .WithParameter("@allowedConnections", StorageJson.SerializeConnectionIds(client.AllowedConnectionIds))
                .WithParameter("@createdAt", SqliteValues.FormatTimestamp(client.CreatedAt))
                .WithParameter("@lastSeenAt", client.LastSeenAt is { } seen ? SqliteValues.FormatTimestamp(seen) : null)
                .WithParameter("@readOnly", SqliteValues.FormatBool(client.ReadOnly))
                .WithParameter("@configTargets", StorageJson.SerializeConfigTargets(client.ConfigTargets));
            command.ExecuteNonQuery();
        }
    }

    /// <inheritdoc />
    public void Delete(Guid id)
    {
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM ai_clients WHERE id = @id";
            command.WithParameter("@id", SqliteValues.FormatGuid(id));
            command.ExecuteNonQuery();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void TouchLastSeen(Guid id, DateTimeOffset when)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ai_clients SET last_seen_at = @when WHERE id = @id";
        command.WithParameter("@when", SqliteValues.FormatTimestamp(when));
        command.WithParameter("@id", SqliteValues.FormatGuid(id));
        command.ExecuteNonQuery();
    }

    private static List<AiClient> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var clients = new List<AiClient>();
        while (reader.Read())
        {
            clients.Add(ReadClient(reader));
        }

        return clients;
    }

    private static AiClient ReadClient(SqliteDataReader reader) => new()
    {
        Id = SqliteValues.ParseGuid(reader.GetString(0)),
        Name = reader.GetString(1),
        Kind = SqliteValues.ParseEnum<AiClientKind>(reader.GetString(2)),
        TokenHash = reader.GetFieldValue<byte[]>(3),
        TokenPrefix = reader.GetString(4),
        IsEnabled = reader.GetInt64(5) != 0,
        AllowedConnectionIds = StorageJson.DeserializeConnectionIds(reader.GetString(6)),
        CreatedAt = SqliteValues.ParseTimestamp(reader.GetString(7)),
        LastSeenAt = reader.GetTimestampOrNull(8),
        ReadOnly = reader.GetInt64(9) != 0,
        ConfigTargets = StorageJson.DeserializeConfigTargets(reader.GetString(10)),
    };
}
