using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// Handle to <c>doorman.db</c>: creates and migrates the file and opens connections. Repositories share one
/// instance and open their own connection per call, so the instance is safe to use from several threads.
/// </summary>
public sealed class DoormanDatabase
{
    private const int BusyTimeoutMilliseconds = 5000;

    private readonly string _connectionString;

    /// <summary>Creates a handle for the database file. Nothing is touched until <see cref="Initialize"/>.</summary>
    /// <param name="databasePath">Full path of the SQLite file.</param>
    public DoormanDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        Path = databasePath;
        _connectionString = CreateConnectionString(databasePath, SqliteOpenMode.ReadWriteCreate);
    }

    /// <summary>Full path of the database file.</summary>
    public string Path { get; }

    /// <summary>
    /// Creates the file (and its folder) when missing, switches it to WAL and applies pending migrations.
    /// Safe to call more than once.
    /// </summary>
    public void Initialize()
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            journal.ExecuteScalar();
        }

        SchemaMigrator.Apply(connection);
    }

    /// <summary>
    /// Opens a new connection with foreign keys enforced and a busy timeout. The caller disposes it.
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var pragmas = connection.CreateCommand();
            pragmas.CommandText = $"PRAGMA foreign_keys=ON; PRAGMA busy_timeout={BusyTimeoutMilliseconds};";
            pragmas.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Writes a consistent copy of the database to <paramref name="destinationPath"/>, overwriting it.</summary>
    /// <param name="destinationPath">Full path of the copy. Its folder must exist.</param>
    public void BackupTo(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        using var source = OpenConnection();

        // No pooling: the copy must not stay open after this method, or it cannot be renamed or deleted on Windows.
        var destinationString = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        using var destination = new SqliteConnection(destinationString);
        destination.Open();
        source.BackupDatabase(destination);

        // The page copy carries the WAL flag of the source; switch the copy to a single self-contained file.
        using var journal = destination.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode=DELETE;";
        journal.ExecuteScalar();
    }

    private static string CreateConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode }.ToString();
}
