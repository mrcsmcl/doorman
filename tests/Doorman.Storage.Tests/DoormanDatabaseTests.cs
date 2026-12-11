using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

public sealed class DoormanDatabaseTests : IDisposable
{
    private readonly TestDatabase _test = new();

    public void Dispose() => _test.Dispose();

    [Fact]
    public void Initialize_TwiceIsIdempotent()
    {
        _test.Database.Initialize();

        Assert.Equal(1L, _test.Scalar("SELECT COUNT(*) FROM schema_version"));
        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
    }

    [Fact]
    public void Initialize_SetsCurrentSchemaVersion()
    {
        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
    }

    [Fact]
    public void Initialize_EnablesWalJournal()
    {
        Assert.Equal("wal", _test.Scalar("PRAGMA journal_mode"));
    }

    [Fact]
    public void Initialize_CreatesFileAndFolderWhenMissing()
    {
        var nested = Path.Combine(_test.Folder, "nested", "doorman.db");
        var database = new DoormanDatabase(nested);

        database.Initialize();

        Assert.True(File.Exists(nested));
        Assert.Equal(nested, database.Path);
    }

    [Fact]
    public void Initialize_CreatesAllTablesAndHistoryIndexes()
    {
        var tables = new HashSet<string>();
        using (var connection = _test.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in new[] { "schema_version", "settings", "vault", "connections", "ai_clients", "history", "events", "saved_queries" })
        {
            Assert.Contains(table, tables);
        }

        var indexes = new HashSet<string>();
        using (var connection = _test.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'history'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                indexes.Add(reader.GetString(0));
            }
        }

        Assert.Contains("ix_history_timestamp", indexes);
        Assert.Contains("ix_history_connection_id", indexes);
        Assert.Contains("ix_history_client_id", indexes);
        Assert.Contains("ix_history_outcome", indexes);
    }

    [Fact]
    public void OpenConnection_EnforcesForeignKeysAndBusyTimeout()
    {
        using var connection = _test.Database.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, command.ExecuteScalar());

        command.CommandText = "PRAGMA busy_timeout";
        Assert.Equal(5000L, command.ExecuteScalar());
    }

    [Fact]
    public void BackupTo_ProducesReadableCopy()
    {
        _test.Execute("INSERT INTO settings (key, value) VALUES ('probe', 'copied')");
        var backupPath = Path.Combine(_test.Folder, "backup.db");

        _test.Database.BackupTo(backupPath);

        Assert.True(File.Exists(backupPath));
        var copy = new DoormanDatabase(backupPath);
        using (var connection = copy.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT value FROM settings WHERE key = 'probe'";
            Assert.Equal("copied", command.ExecuteScalar());
        }

        SqliteConnection.ClearAllPools();
    }
}
