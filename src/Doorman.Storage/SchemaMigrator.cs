using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>Applies the numbered schema migrations recorded in the schema_version table.</summary>
internal static class SchemaMigrator
{
    /// <summary>Migration 1: the full schema of docs/PLAN.md section 10.</summary>
    private const string Migration1 = """
        CREATE TABLE settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE vault (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            salt BLOB NOT NULL,
            iterations INTEGER NOT NULL,
            password_wrapped_key BLOB,
            windows_wrapped_key BLOB,
            created_at TEXT NOT NULL
        );

        CREATE TABLE connections (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            description TEXT NOT NULL,
            kind TEXT NOT NULL,
            environment TEXT NOT NULL,
            data_source TEXT NOT NULL,
            database TEXT,
            username TEXT,
            use_windows_auth INTEGER NOT NULL,
            encrypted_password BLOB,
            is_enabled INTEGER NOT NULL,
            enabled_until TEXT,
            last_used_at TEXT,
            rules_json TEXT NOT NULL,
            permissions_json TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE ai_clients (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            kind TEXT NOT NULL,
            token_hash BLOB NOT NULL UNIQUE,
            token_prefix TEXT NOT NULL,
            is_enabled INTEGER NOT NULL,
            allowed_connections_json TEXT NOT NULL,
            created_at TEXT NOT NULL,
            last_seen_at TEXT
        );

        CREATE TABLE history (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            timestamp TEXT NOT NULL,
            client_id TEXT,
            client_name TEXT NOT NULL,
            connection_id TEXT,
            connection_name TEXT,
            tool TEXT NOT NULL,
            operations TEXT NOT NULL,
            encrypted_sql BLOB,
            duration_ms INTEGER,
            row_count INTEGER,
            affected_rows INTEGER,
            outcome TEXT NOT NULL,
            reason TEXT,
            reason_detail TEXT,
            encrypted_error BLOB
        );

        CREATE INDEX ix_history_timestamp ON history (timestamp);
        CREATE INDEX ix_history_connection_id ON history (connection_id);
        CREATE INDEX ix_history_client_id ON history (client_id);
        CREATE INDEX ix_history_outcome ON history (outcome);

        CREATE TABLE events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            timestamp TEXT NOT NULL,
            type TEXT NOT NULL,
            subject TEXT
        );
        """;

    /// <summary>Version 0.2: AI instructions and Oracle wallet per connection, read-only AI clients.</summary>
    private const string Migration2 = """
        ALTER TABLE connections ADD COLUMN ai_instructions TEXT NOT NULL DEFAULT '';
        ALTER TABLE connections ADD COLUMN use_wallet INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE ai_clients ADD COLUMN read_only INTEGER NOT NULL DEFAULT 0;
        """;

    /// <summary>Version 0.3: tns alias, write user and extra options, client config targets, grants and saved queries.</summary>
    private const string Migration3 = """
        ALTER TABLE connections ADD COLUMN tns_alias TEXT NULL;
        ALTER TABLE connections ADD COLUMN write_username TEXT NULL;
        ALTER TABLE connections ADD COLUMN write_password BLOB NULL;
        ALTER TABLE connections ADD COLUMN extra_options TEXT NOT NULL DEFAULT '';
        ALTER TABLE ai_clients ADD COLUMN config_targets TEXT NOT NULL DEFAULT '[]';
        ALTER TABLE history ADD COLUMN estimated_rows INTEGER NULL;
        ALTER TABLE history ADD COLUMN via_grant INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE saved_queries (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            description TEXT NOT NULL DEFAULT '',
            connection_id TEXT NOT NULL,
            encrypted_sql BLOB NOT NULL,
            parameters TEXT NOT NULL DEFAULT '[]',
            skip_approval INTEGER NOT NULL DEFAULT 0,
            approved_sql_hash BLOB NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        """;

    /// <summary>SQL Console: who started each history entry (AI or Console).</summary>
    private const string Migration4 = """
        ALTER TABLE history ADD COLUMN origin TEXT NOT NULL DEFAULT 'Ai';
        """;

    /// <summary>
    /// AI assistant: whether each connection allows it (null: the environment's default, on for development only) and
    /// the provider, model, sizes and estimated cost of each call.
    /// </summary>
    private const string Migration5 = """
        ALTER TABLE connections ADD COLUMN assistant_allowed INTEGER NULL;
        ALTER TABLE history ADD COLUMN assistant_provider TEXT NULL;
        ALTER TABLE history ADD COLUMN assistant_model TEXT NULL;
        ALTER TABLE history ADD COLUMN assistant_input_chars INTEGER NULL;
        ALTER TABLE history ADD COLUMN assistant_output_chars INTEGER NULL;
        ALTER TABLE history ADD COLUMN assistant_cost_usd REAL NULL;
        """;

    private static readonly (int Version, string Sql)[] Migrations =
        [(1, Migration1), (2, Migration2), (3, Migration3), (4, Migration4), (5, Migration5)];

    /// <summary>Runs every migration newer than the recorded version, each in its own immediate transaction.</summary>
    public static void Apply(SqliteConnection connection)
    {
        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);");

        foreach (var (version, sql) in Migrations)
        {
            Execute(connection, "BEGIN IMMEDIATE;");
            try
            {
                // Re-read the version under the write lock: another process may have migrated already.
                if (ReadVersion(connection) < version)
                {
                    Execute(connection, sql);
                    Execute(connection, "DELETE FROM schema_version;");

                    using var insert = connection.CreateCommand();
                    insert.CommandText = "INSERT INTO schema_version (version) VALUES (@version);";
                    insert.WithParameter("@version", version);
                    insert.ExecuteNonQuery();
                }

                Execute(connection, "COMMIT;");
            }
            catch
            {
                try
                {
                    Execute(connection, "ROLLBACK;");
                }
                catch (SqliteException)
                {
                    // The failing statement may already have ended the transaction.
                }

                throw;
            }
        }
    }

    private static int ReadVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version;";
        return (int)(long)command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
