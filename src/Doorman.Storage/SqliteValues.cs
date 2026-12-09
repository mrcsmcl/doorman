using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// Storage formats shared by the repositories (docs/PLAN.md section 10): timestamps as UTC text,
/// GUIDs as lowercase text, enums by name, booleans as 0/1, binary as BLOB.
/// </summary>
internal static class SqliteValues
{
    /// <summary>Extended result code of a UNIQUE constraint violation.</summary>
    public const int UniqueConstraintErrorCode = 2067;

    private const string TimestampFormat = "O";

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    public static string FormatGuid(Guid value) => value.ToString("D", CultureInfo.InvariantCulture);

    public static Guid ParseGuid(string text) => Guid.ParseExact(text, "D");

    public static long FormatBool(bool value) => value ? 1 : 0;

    public static string FormatEnum<T>(T value) where T : struct, Enum => value.ToString();

    public static T ParseEnum<T>(string text) where T : struct, Enum => Enum.Parse<T>(text);

    /// <summary>Returns the rowid of the last INSERT made on this connection.</summary>
    public static long LastInsertRowId(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_insert_rowid();";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Adds a parameter; null becomes SQL NULL.</summary>
    public static SqliteCommand WithParameter(this SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public static string? GetStringOrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static byte[]? GetBytesOrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<byte[]>(ordinal);

    public static long? GetInt64OrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static int? GetInt32OrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : (int)reader.GetInt64(ordinal);

    public static Guid? GetGuidOrNull(this SqliteDataReader reader, int ordinal) =>
        reader.GetStringOrNull(ordinal) is { } text ? ParseGuid(text) : null;

    public static DateTimeOffset? GetTimestampOrNull(this SqliteDataReader reader, int ordinal) =>
        reader.GetStringOrNull(ordinal) is { } text ? ParseTimestamp(text) : null;

    public static T? GetEnumOrNull<T>(this SqliteDataReader reader, int ordinal) where T : struct, Enum =>
        reader.GetStringOrNull(ordinal) is { } text ? ParseEnum<T>(text) : null;
}
