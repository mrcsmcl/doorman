using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>Stores the vault key material in the single row (id = 1) of the <c>vault</c> table.</summary>
public sealed class SqliteVaultKeyStore : IVaultKeyStore
{
    private const string UpsertSql = """
        INSERT INTO vault (id, salt, iterations, password_wrapped_key, windows_wrapped_key, created_at)
        VALUES (1, @salt, @iterations, @passwordWrappedKey, @windowsWrappedKey, @createdAt)
        ON CONFLICT(id) DO UPDATE SET
            salt = excluded.salt,
            iterations = excluded.iterations,
            password_wrapped_key = excluded.password_wrapped_key,
            windows_wrapped_key = excluded.windows_wrapped_key,
            created_at = excluded.created_at
        """;

    private readonly DoormanDatabase _database;

    /// <summary>Creates a store over an initialized database.</summary>
    public SqliteVaultKeyStore(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public VaultKeyMaterial? Load()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT salt, iterations, password_wrapped_key, windows_wrapped_key, created_at FROM vault WHERE id = 1";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new VaultKeyMaterial
        {
            Salt = reader.GetFieldValue<byte[]>(0),
            Iterations = (int)reader.GetInt64(1),
            PasswordWrappedKey = reader.GetBytesOrNull(2),
            WindowsWrappedKey = reader.GetBytesOrNull(3),
            CreatedAt = SqliteValues.ParseTimestamp(reader.GetString(4)),
        };
    }

    /// <inheritdoc />
    public void Save(VaultKeyMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = UpsertSql;
        command
            .WithParameter("@salt", material.Salt)
            .WithParameter("@iterations", material.Iterations)
            .WithParameter("@passwordWrappedKey", material.PasswordWrappedKey)
            .WithParameter("@windowsWrappedKey", material.WindowsWrappedKey)
            .WithParameter("@createdAt", SqliteValues.FormatTimestamp(material.CreatedAt));
        command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public void Delete()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM vault WHERE id = 1";
        command.ExecuteNonQuery();
    }
}
