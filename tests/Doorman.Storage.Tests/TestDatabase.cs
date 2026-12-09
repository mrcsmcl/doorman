using Doorman.Storage;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>
/// An initialized database in its own temporary folder. xUnit creates one instance per test, so every test
/// starts from an empty file. The folder is removed on dispose.
/// </summary>
public sealed class TestDatabase : IDisposable
{
    public TestDatabase()
    {
        Folder = Path.Combine(Path.GetTempPath(), "doorman-storage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        Database = new DoormanDatabase(Path.Combine(Folder, "doorman.db"));
        Database.Initialize();
    }

    public string Folder { get; }

    public DoormanDatabase Database { get; }

    /// <summary>Runs a scalar query on a fresh connection, for checks that bypass the repositories.</summary>
    public object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command.ExecuteScalar();
    }

    /// <summary>Runs a non-query statement on a fresh connection, for setting up raw rows.</summary>
    public void Execute(string sql)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        // Pooled connections keep the files open on Windows; release them before deleting.
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the temp folder is cleaned up by the OS eventually.
        }
    }
}
