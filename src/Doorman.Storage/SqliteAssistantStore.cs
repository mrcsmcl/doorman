using System.Globalization;
using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// Keeps the assistant's encrypted key and call counter in their own rows of <c>settings</c>, apart from
/// <see cref="AppSettings"/>: neither is a setting, and the key must not follow the settings into the exports.
/// </summary>
public sealed class SqliteAssistantStore : IAssistantStore
{
    private const string KeyRow = "assistant_key";

    /// <summary>"yyyy-MM-dd N": the last day with calls and how many. Older days are not kept.</summary>
    private const string CallsRow = "assistant_calls";

    private const string DayFormat = "yyyy-MM-dd";

    private readonly DoormanDatabase _database;

    /// <summary>Creates a store over an initialized database.</summary>
    public SqliteAssistantStore(DoormanDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public byte[]? LoadEncryptedKey()
    {
        using var connection = _database.OpenConnection();
        return ReadKey(connection);
    }

    /// <inheritdoc />
    public void SaveEncryptedKey(byte[]? encryptedKey)
    {
        using var connection = _database.OpenConnection();
        WriteKey(connection, null, encryptedKey);
    }

    /// <inheritdoc />
    public int GetCallCount(DateOnly day)
    {
        using var connection = _database.OpenConnection();
        return ParseCalls(Read(connection, null, CallsRow), day);
    }

    /// <inheritdoc />
    public bool TryCountCall(DateOnly day, int limit)
    {
        using var connection = _database.OpenConnection();

        // An immediate transaction: it takes the write lock before reading, so two calls cannot use the same slot.
        using var transaction = connection.BeginTransaction(deferred: false);
        var calls = ParseCalls(Read(connection, transaction, CallsRow), day);
        if (calls >= limit)
        {
            return false;
        }

        Write(connection, transaction, CallsRow,
            string.Create(CultureInfo.InvariantCulture, $"{day.ToString(DayFormat, CultureInfo.InvariantCulture)} {calls + 1}"));
        transaction.Commit();
        return true;
    }

    /// <summary>The encrypted key, on the given connection.</summary>
    internal static byte[]? ReadKey(SqliteConnection connection)
    {
        try
        {
            return Read(connection, null, KeyRow) is { Length: > 0 } text ? Convert.FromBase64String(text) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Writes or removes the key, inside <paramref name="transaction"/> when one is given.</summary>
    internal static void WriteKey(SqliteConnection connection, SqliteTransaction? transaction, byte[]? encryptedKey) =>
        Write(connection, transaction, KeyRow, encryptedKey is null ? null : Convert.ToBase64String(encryptedKey));

    private static int ParseCalls(string? value, DateOnly day)
    {
        var parts = value?.Split(' ');
        return parts is [var stored, var count]
            && stored == day.ToString(DayFormat, CultureInfo.InvariantCulture)
            && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var calls)
                ? calls
                : 0;
    }

    private static string? Read(SqliteConnection connection, SqliteTransaction? transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM settings WHERE key = @key";
        command.WithParameter("@key", key);
        return command.ExecuteScalar() as string;
    }

    private static void Write(SqliteConnection connection, SqliteTransaction? transaction, string key, string? value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = value is null
            ? "DELETE FROM settings WHERE key = @key"
            : "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.WithParameter("@key", key);
        if (value is not null)
        {
            command.WithParameter("@value", value);
        }

        command.ExecuteNonQuery();
    }
}
