using System.Text.Json;
using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// Keeps the whole <see cref="AppSettings"/> as one JSON value in <c>settings(key = 'app')</c>.
/// </summary>
public sealed class SqliteSettingsStore : ISettingsStore
{
    private const string SettingKey = "app";

    private readonly DoormanDatabase _database;

    /// <summary>Creates a store over an initialized database.</summary>
    public SqliteSettingsStore(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    /// <remarks>Returns defaults when nothing is stored or the stored value cannot be read.</remarks>
    public AppSettings Load()
    {
        string? json;
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT value FROM settings WHERE key = @key";
            command.WithParameter("@key", SettingKey);
            json = command.ExecuteScalar() as string;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, StorageJson.Options) ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    /// <inheritdoc />
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        using (var connection = _database.OpenConnection())
        {
            Write(connection, null, settings);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raises <see cref="Changed"/> after a bulk change made outside the store (backup restore).</summary>
    internal void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Writes the settings on the given connection, inside <paramref name="transaction"/> when one is given.</summary>
    internal static void Write(SqliteConnection connection, SqliteTransaction? transaction, AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, StorageJson.Options);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        command.WithParameter("@key", SettingKey).WithParameter("@value", json);
        command.ExecuteNonQuery();
    }
}
