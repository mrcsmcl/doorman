using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>SQLite implementation of <see cref="IConnectionRepository"/> over the <c>connections</c> table.</summary>
/// <remarks>
/// On update, <c>last_used_at</c> is kept as stored: only <see cref="TouchLastUsed"/> changes it, so a save of a
/// profile loaded earlier cannot roll the timestamp back.
/// </remarks>
public sealed class SqliteConnectionRepository : IConnectionRepository
{
    private const string ColumnList =
        "id, name, description, kind, environment, data_source, database, username, use_windows_auth, " +
        "encrypted_password, is_enabled, enabled_until, last_used_at, rules_json, permissions_json, " +
        "created_at, updated_at, ai_instructions, use_wallet, tns_alias, write_username, write_password, extra_options, " +
        "assistant_allowed";

    private const string UpsertSql = """
        INSERT INTO connections (id, name, description, kind, environment, data_source, database, username,
            use_windows_auth, encrypted_password, is_enabled, enabled_until, last_used_at, rules_json,
            permissions_json, created_at, updated_at, ai_instructions, use_wallet, tns_alias, write_username,
            write_password, extra_options, assistant_allowed)
        VALUES (@id, @name, @description, @kind, @environment, @dataSource, @database, @username,
            @useWindowsAuthentication, @encryptedPassword, @isEnabled, @enabledUntil, @lastUsedAt, @rulesJson,
            @permissionsJson, @createdAt, @updatedAt, @aiInstructions, @useWallet, @tnsAlias, @writeUsername,
            @writePassword, @extraOptions, @assistantAllowed)
        ON CONFLICT(id) DO UPDATE SET
            tns_alias = excluded.tns_alias,
            write_username = excluded.write_username,
            write_password = excluded.write_password,
            extra_options = excluded.extra_options,
            assistant_allowed = excluded.assistant_allowed,
            ai_instructions = excluded.ai_instructions,
            use_wallet = excluded.use_wallet,
            name = excluded.name,
            description = excluded.description,
            kind = excluded.kind,
            environment = excluded.environment,
            data_source = excluded.data_source,
            database = excluded.database,
            username = excluded.username,
            use_windows_auth = excluded.use_windows_auth,
            encrypted_password = excluded.encrypted_password,
            is_enabled = excluded.is_enabled,
            enabled_until = excluded.enabled_until,
            rules_json = excluded.rules_json,
            permissions_json = excluded.permissions_json,
            created_at = excluded.created_at,
            updated_at = excluded.updated_at
        """;

    private readonly DoormanDatabase _database;

    /// <summary>Creates a repository over an initialized database.</summary>
    public SqliteConnectionRepository(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public IReadOnlyList<ConnectionProfile> GetAll()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM connections ORDER BY name COLLATE NOCASE";
        return ReadAll(command);
    }

    /// <inheritdoc />
    public ConnectionProfile? GetById(Guid id)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM connections WHERE id = @id";
        command.WithParameter("@id", SqliteValues.FormatGuid(id));
        return ReadAll(command).FirstOrDefault();
    }

    /// <inheritdoc />
    public ConnectionProfile? GetByName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM connections WHERE name = @name COLLATE NOCASE";
        command.WithParameter("@name", name);
        return ReadAll(command).FirstOrDefault();
    }

    /// <inheritdoc />
    public void Save(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        using (var connection = _database.OpenConnection())
        {
            Upsert(connection, null, profile);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raises <see cref="Changed"/> after a bulk change made outside the repository (backup restore).</summary>
    internal void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Insert or update on the given connection, inside <paramref name="transaction"/> when one is given.</summary>
    internal static void Upsert(SqliteConnection connection, SqliteTransaction? transaction, ConnectionProfile profile)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = UpsertSql;
            command
                .WithParameter("@id", SqliteValues.FormatGuid(profile.Id))
                .WithParameter("@name", profile.Name)
                .WithParameter("@description", profile.Description)
                .WithParameter("@kind", SqliteValues.FormatEnum(profile.Kind))
                .WithParameter("@environment", SqliteValues.FormatEnum(profile.Environment))
                .WithParameter("@dataSource", profile.DataSource)
                .WithParameter("@database", profile.Database)
                .WithParameter("@username", profile.Username)
                .WithParameter("@useWindowsAuthentication", SqliteValues.FormatBool(profile.UseWindowsAuthentication))
                .WithParameter("@encryptedPassword", profile.EncryptedPassword)
                .WithParameter("@isEnabled", SqliteValues.FormatBool(profile.IsEnabled))
                .WithParameter("@enabledUntil", profile.EnabledUntil is { } until ? SqliteValues.FormatTimestamp(until) : null)
                .WithParameter("@lastUsedAt", profile.LastUsedAt is { } used ? SqliteValues.FormatTimestamp(used) : null)
                .WithParameter("@rulesJson", StorageJson.SerializeRules(profile.Rules))
                .WithParameter("@permissionsJson", StorageJson.SerializePermissions(profile.Permissions))
                .WithParameter("@createdAt", SqliteValues.FormatTimestamp(profile.CreatedAt))
                .WithParameter("@updatedAt", SqliteValues.FormatTimestamp(profile.UpdatedAt))
                .WithParameter("@aiInstructions", profile.AiInstructions)
                .WithParameter("@useWallet", SqliteValues.FormatBool(profile.UseWallet))
                .WithParameter("@tnsAlias", profile.TnsAlias)
                .WithParameter("@writeUsername", profile.WriteUsername)
                .WithParameter("@writePassword", profile.EncryptedWritePassword)
                .WithParameter("@extraOptions", profile.ExtraOptions)
                .WithParameter("@assistantAllowed", profile.AssistantAllowed is { } allowed ? SqliteValues.FormatBool(allowed) : null);

            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SqliteValues.UniqueConstraintErrorCode)
            {
                // The only UNIQUE column is name: the id conflict is handled by the upsert.
                throw new InvalidOperationException("A connection with this name already exists.", ex);
            }
        }
    }

    /// <inheritdoc />
    public void Delete(Guid id)
    {
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // Saved queries belong to one connection and die with it.
            command.CommandText = """
                DELETE FROM saved_queries WHERE connection_id = @id;
                DELETE FROM connections WHERE id = @id;
                """;
            command.WithParameter("@id", SqliteValues.FormatGuid(id));
            command.ExecuteNonQuery();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void TouchLastUsed(Guid id, DateTimeOffset when)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE connections SET last_used_at = @when WHERE id = @id";
        command.WithParameter("@when", SqliteValues.FormatTimestamp(when));
        command.WithParameter("@id", SqliteValues.FormatGuid(id));
        command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public void ClearEncryptedPasswords()
    {
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE connections SET encrypted_password = NULL, write_password = NULL";
            command.ExecuteNonQuery();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static List<ConnectionProfile> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var profiles = new List<ConnectionProfile>();
        while (reader.Read())
        {
            profiles.Add(ReadProfile(reader));
        }

        return profiles;
    }

    private static ConnectionProfile ReadProfile(SqliteDataReader reader) => new()
    {
        Id = SqliteValues.ParseGuid(reader.GetString(0)),
        Name = reader.GetString(1),
        Description = reader.GetString(2),
        Kind = SqliteValues.ParseEnum<DatabaseKind>(reader.GetString(3)),
        Environment = SqliteValues.ParseEnum<EnvironmentKind>(reader.GetString(4)),
        DataSource = reader.GetString(5),
        Database = reader.GetStringOrNull(6),
        Username = reader.GetStringOrNull(7),
        UseWindowsAuthentication = reader.GetInt64(8) != 0,
        EncryptedPassword = reader.GetBytesOrNull(9),
        IsEnabled = reader.GetInt64(10) != 0,
        EnabledUntil = reader.GetTimestampOrNull(11),
        LastUsedAt = reader.GetTimestampOrNull(12),
        Rules = StorageJson.DeserializeRules(reader.GetString(13)),
        Permissions = StorageJson.DeserializePermissions(reader.GetString(14)),
        CreatedAt = SqliteValues.ParseTimestamp(reader.GetString(15)),
        UpdatedAt = SqliteValues.ParseTimestamp(reader.GetString(16)),
        AiInstructions = reader.GetString(17),
        UseWallet = reader.GetInt64(18) != 0,
        TnsAlias = reader.GetStringOrNull(19),
        WriteUsername = reader.GetStringOrNull(20),
        EncryptedWritePassword = reader.GetBytesOrNull(21),
        ExtraOptions = reader.GetString(22),
        AssistantAllowed = reader.GetInt64OrNull(23) is { } allowed ? allowed != 0 : null,
    };
}
