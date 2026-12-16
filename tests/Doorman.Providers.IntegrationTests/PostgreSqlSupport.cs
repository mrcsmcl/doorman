using System.Runtime.CompilerServices;
using Doorman.Core;
using Npgsql;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Marks a test that needs a PostgreSQL server; skipped (not failed) when none is configured or reachable. The
/// server is named by the DOORMAN_TEST_POSTGRES environment variable (an Npgsql connection string for a user that
/// can create databases and roles); nothing is probed when it is not set.
/// </summary>
public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (!PostgreSqlServer.IsAvailable)
        {
            Skip = "No PostgreSQL server (set DOORMAN_TEST_POSTGRES to an Npgsql connection string).";
        }
    }
}

/// <summary>Theory version of <see cref="PostgreSqlFactAttribute"/>.</summary>
public sealed class PostgreSqlTheoryAttribute : TheoryAttribute
{
    public PostgreSqlTheoryAttribute()
    {
        if (!PostgreSqlServer.IsAvailable)
        {
            Skip = "No PostgreSQL server (set DOORMAN_TEST_POSTGRES to an Npgsql connection string).";
        }
    }
}

internal static class PostgreSqlServer
{
    public const string Variable = "DOORMAN_TEST_POSTGRES";

    public static readonly bool IsAvailable = Probe();

    public static NpgsqlConnectionStringBuilder Admin =>
        new(Environment.GetEnvironmentVariable(Variable) ?? string.Empty) { Timeout = 10, Pooling = false };

    /// <summary>A profile for <paramref name="database"/> with the admin user's address and name.</summary>
    public static ConnectionProfile Profile(string database, string? username = null) => new()
    {
        Name = "PG_TEST",
        Kind = DatabaseKind.PostgreSql,
        DataSource = Admin.Port == NpgsqlConnection.DefaultPort ? Admin.Host! : $"{Admin.Host}:{Admin.Port}",
        Database = database,
        Username = username ?? Admin.Username,
        ExtraOptions = Admin.SslMode == SslMode.Disable ? "SSL Mode=Disable" : string.Empty,
    };

    public static string? AdminPassword => Admin.Password;

    private static bool Probe()
    {
        // The provider turns Npgsql's SQL rewriting off before any command exists; the helpers here follow it.
        RuntimeHelpers.RunClassConstructor(typeof(PostgreSqlProvider).TypeHandle);
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            return false;
        }

        try
        {
            using var connection = new NpgsqlConnection(Admin.ConnectionString);
            connection.Open();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// A throw-away database with a table items(id, name) holding three rows, a view and a function. Disposing drops
/// it, closing any connection still open on it.
/// </summary>
internal sealed class TempPgDatabase : IAsyncDisposable
{
    private TempPgDatabase(string name) => Name = name;

    public string Name { get; }

    public static async Task<TempPgDatabase> CreateAsync()
    {
        var db = new TempPgDatabase("doorman_it_" + Guid.NewGuid().ToString("N"));
        await RunOnAsync(PostgreSqlServer.Admin.Database ?? "postgres", $"CREATE DATABASE \"{db.Name}\"");
        await db.RunAsync("CREATE TABLE items (id integer PRIMARY KEY, name varchar(50) NOT NULL)");
        await db.RunAsync("INSERT INTO items VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        await db.RunAsync("COMMENT ON COLUMN items.name IS 'Item name'");
        await db.RunAsync("CREATE VIEW item_names AS SELECT name FROM items");
        await db.RunAsync(
            "CREATE FUNCTION add_one(x integer) RETURNS integer LANGUAGE sql IMMUTABLE AS $$ SELECT x + 1 $$");
        return db;
    }

    /// <summary>Runs one statement on this database as the admin user.</summary>
    public Task RunAsync(string sql) => RunOnAsync(Name, sql);

    public async Task<long> CountAsync()
    {
        await using var connection = await OpenAsync(Name);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM items", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>name of the row with the given id, read by a separate connection (committed data only).</summary>
    public async Task<string?> NameAsync(int id)
    {
        await using var connection = await OpenAsync(Name);
        await using var command = new NpgsqlCommand("SELECT name FROM items WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return (string?)await command.ExecuteScalarAsync();
    }

    /// <summary>Every row of <paramref name="sql"/> as "value|value", read by a separate connection (committed data only).</summary>
    public async Task<List<string>> RowsAsync(string sql)
    {
        await using var connection = await OpenAsync(Name);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join("|", values.Select(value => value is DBNull ? "NULL" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await RunOnAsync(PostgreSqlServer.Admin.Database ?? "postgres", $"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    internal static async Task RunOnAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<NpgsqlConnection> OpenAsync(string database)
    {
        var builder = PostgreSqlServer.Admin;
        builder.Database = database;
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}

/// <summary>
/// Two throw-away login roles for one <see cref="TempPgDatabase"/>: a reader (SELECT on items) and a writer (SELECT,
/// INSERT, UPDATE on items), with random names and passwords. Dispose before the database.
/// </summary>
internal sealed class PgRolePair : IAsyncDisposable
{
    private readonly TempPgDatabase _db;

    private PgRolePair(TempPgDatabase db, string suffix)
    {
        _db = db;
        Reader = "doorman_it_r_" + suffix;
        Writer = "doorman_it_w_" + suffix;
        ReaderPassword = "Rd" + Guid.NewGuid().ToString("N");
        WriterPassword = "Wr" + Guid.NewGuid().ToString("N");
    }

    public string Reader { get; }

    public string ReaderPassword { get; }

    public string Writer { get; }

    public string WriterPassword { get; }

    public static async Task<PgRolePair> CreateAsync(TempPgDatabase db)
    {
        var pair = new PgRolePair(db, Guid.NewGuid().ToString("N")[..12]);
        var admin = PostgreSqlServer.Admin.Database ?? "postgres";
        try
        {
            await TempPgDatabase.RunOnAsync(admin, $"CREATE ROLE {pair.Reader} LOGIN PASSWORD '{pair.ReaderPassword}'");
            await TempPgDatabase.RunOnAsync(admin, $"CREATE ROLE {pair.Writer} LOGIN PASSWORD '{pair.WriterPassword}'");
            // Before PostgreSQL 15 every role could create objects in the public schema.
            await db.RunAsync("REVOKE CREATE ON SCHEMA public FROM PUBLIC");
            await db.RunAsync($"GRANT SELECT ON items TO {pair.Reader}");
            await db.RunAsync($"GRANT SELECT, INSERT, UPDATE ON items TO {pair.Writer}");
            return pair;
        }
        catch
        {
            await pair.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        var admin = PostgreSqlServer.Admin.Database ?? "postgres";
        await _db.RunAsync(
            $"DO $$ BEGIN IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{Reader}') THEN DROP OWNED BY {Reader}; END IF; " +
            $"IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{Writer}') THEN DROP OWNED BY {Writer}; END IF; END $$");
        await TempPgDatabase.RunOnAsync(admin, $"DROP ROLE IF EXISTS {Reader}");
        await TempPgDatabase.RunOnAsync(admin, $"DROP ROLE IF EXISTS {Writer}");
    }
}
