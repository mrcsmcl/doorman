using System.Globalization;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Marks a test that needs a MySQL or MariaDB server; skipped (not failed) when none is configured or reachable. The
/// server is named by the DOORMAN_TEST_MYSQL environment variable (a MySqlConnector connection string for a user that can
/// create databases and users); nothing is probed when it is not set.
/// </summary>
public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (!MySqlServer.IsAvailable)
        {
            Skip = "No MySQL server (set DOORMAN_TEST_MYSQL to a MySqlConnector connection string).";
        }
    }
}

internal static class MySqlServer
{
    public const string Variable = "DOORMAN_TEST_MYSQL";

    public static readonly bool IsAvailable = Probe();

    public static MySqlConnectionStringBuilder Admin =>
        new(Environment.GetEnvironmentVariable(Variable) ?? string.Empty) { ConnectionTimeout = 10, Pooling = false };

    /// <summary>A profile for <paramref name="database"/> with the admin user's address and name.</summary>
    public static ConnectionProfile Profile(string database, string? username = null) => new()
    {
        Name = "MY_TEST",
        Kind = DatabaseKind.MySql,
        DataSource = $"{Admin.Server}:{Admin.Port}",
        Database = database,
        Username = username ?? Admin.UserID,
        ExtraOptions = $"SSL Mode={Admin.SslMode};Allow Public Key Retrieval={Admin.AllowPublicKeyRetrieval}",
    };

    private static bool Probe()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            return false;
        }

        try
        {
            using var connection = new MySqlConnection(Admin.ConnectionString);
            connection.Open();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>A throw-away database with a table items(id, name) holding three rows, a view, a function and a procedure. Disposing drops it.</summary>
internal sealed class TempMySqlDatabase : IAsyncDisposable
{
    private readonly List<string> _users = [];

    private TempMySqlDatabase(string name) => Name = name;

    public string Name { get; }

    public static async Task<TempMySqlDatabase> CreateAsync()
    {
        var db = new TempMySqlDatabase("doorman_it_" + Guid.NewGuid().ToString("N"));
        await RunOnAsync(string.Empty, $"CREATE DATABASE `{db.Name}` CHARACTER SET utf8mb4");
        await db.RunAsync("CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL COMMENT 'Item name') ENGINE = InnoDB");
        await db.RunAsync("INSERT INTO items VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        await db.RunAsync("CREATE VIEW item_names AS SELECT name FROM items");
        await db.RunAsync("CREATE FUNCTION add_one(x INT) RETURNS INT DETERMINISTIC NO SQL RETURN x + 1");
        await db.RunAsync("CREATE PROCEDURE all_items(lowest INT) SELECT id, name FROM items WHERE id >= lowest ORDER BY id");
        return db;
    }

    public Task RunAsync(string sql) => RunOnAsync(Name, sql);

    /// <summary>First column of the first row, read by a separate connection (committed data only).</summary>
    public async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = await OpenAsync(Name);
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>A throw-away user with the given privileges on every table of this database. Returns its password.</summary>
    public async Task<(string User, string Password)> CreateUserAsync(string privileges)
    {
        var user = "dmn_" + Guid.NewGuid().ToString("N")[..12];
        var password = "Pw" + Guid.NewGuid().ToString("N");
        _users.Add(user);
        await RunAsync($"CREATE USER '{user}'@'%' IDENTIFIED BY '{password}'");
        await RunAsync($"GRANT {privileges} ON `{Name}`.* TO '{user}'@'%'");
        return (user, password);
    }

    public async ValueTask DisposeAsync()
    {
        await MySqlConnection.ClearAllPoolsAsync();
        await RunOnAsync(string.Empty, $"DROP DATABASE IF EXISTS `{Name}`");
        foreach (var user in _users)
        {
            await RunOnAsync(string.Empty, $"DROP USER IF EXISTS '{user}'@'%'");
        }
    }

    private static async Task RunOnAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<MySqlConnection> OpenAsync(string database)
    {
        var builder = MySqlServer.Admin;
        builder.Database = database;
        var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
