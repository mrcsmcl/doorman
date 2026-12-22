using System.Data.Common;

namespace Doorman.Providers;

/// <summary>Runs parameterized metadata queries and maps their rows.</summary>
internal static class MetadataQuery
{
    /// <summary>Timeout for metadata queries, in seconds.</summary>
    public const int TimeoutSeconds = 30;

    /// <summary>Runs a query and maps every row with <paramref name="map"/>.</summary>
    public static async Task<List<T>> ListAsync<T>(
        DbConnection connection,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<DbDataReader, T> map,
        CancellationToken ct,
        Action<DbCommand>? configure = null,
        DbTransaction? transaction = null)
    {
        using DbCommand command = CreateCommand(connection, sql, parameters, transaction);
        configure?.Invoke(command);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        using DbDataReader reader = await command.ExecuteReaderAsync(ct);

        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    /// <summary>Runs a query and returns its first column of the first row (DBNull when empty or null).</summary>
    public static async Task<object?> ScalarAsync(
        DbConnection connection,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken ct)
    {
        using DbCommand command = CreateCommand(connection, sql, parameters);
        using var registration = DbCommands.CancelOnCancellation(command, ct);
        return await command.ExecuteScalarAsync(ct);
    }

    private static DbCommand CreateCommand(
        DbConnection connection,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        DbTransaction? transaction = null)
    {
        DbCommand command = DbCommands.Create(connection, sql, TimeoutSeconds, transaction);
        foreach (var (name, value) in parameters)
        {
            DbCommands.AddParameter(command, name, value ?? DBNull.Value);
        }

        return command;
    }
}
