using Microsoft.Data.SqlClient;

namespace Doorman.Providers.IntegrationTests;

/// <summary>Marks a test that needs SQL Server LocalDB; skipped (not failed) when it is unavailable.</summary>
public sealed class LocalDbFactAttribute : FactAttribute
{
    public LocalDbFactAttribute()
    {
        if (!LocalDb.IsAvailable)
        {
            Skip = "SQL Server LocalDB (MSSQLLocalDB) is not available.";
        }
    }
}

/// <summary>A theory that needs SQL Server LocalDB; skipped (not failed) when it is unavailable.</summary>
public sealed class LocalDbTheoryAttribute : TheoryAttribute
{
    public LocalDbTheoryAttribute()
    {
        if (!LocalDb.IsAvailable)
        {
            Skip = "SQL Server LocalDB (MSSQLLocalDB) is not available.";
        }
    }
}

internal static class LocalDb
{
    public const string Instance = @"(localdb)\MSSQLLocalDB";

    public static readonly bool IsAvailable = Probe();

    public static string MasterConnectionString =>
        new SqlConnectionStringBuilder
        {
            DataSource = Instance,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 30,
        }.ConnectionString;

    private static bool Probe()
    {
        try
        {
            using var connection = new SqlConnection(MasterConnectionString);
            connection.Open();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>A throw-away database on LocalDB with a table ITEMS(ID, NAME) holding three rows.</summary>
internal sealed class TempDatabase : IAsyncDisposable
{
    private TempDatabase(string name) => Name = name;

    public string Name { get; }

    public static async Task<TempDatabase> CreateAsync()
    {
        var db = new TempDatabase("doorman_it_" + Guid.NewGuid().ToString("N"));
        await RunOnAsync("master", $"CREATE DATABASE [{db.Name}]");
        await RunOnAsync(
            db.Name,
            "CREATE TABLE ITEMS (ID INT PRIMARY KEY, NAME NVARCHAR(50) NOT NULL);" +
            "INSERT INTO ITEMS VALUES (1, N'a'), (2, N'b'), (3, N'c');");
        return db;
    }

    /// <summary>Runs one batch on this database (for example a CREATE VIEW).</summary>
    public Task RunAsync(string sql) => RunOnAsync(Name, sql);

    public async Task<long> CountAsync()
    {
        await using var connection = new SqlConnection(ConnectionString(Name));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT COUNT(*) FROM ITEMS", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>NAME of the row with the given ID, read by a separate connection (so only committed data is seen).</summary>
    public async Task<string?> NameAsync(int id)
    {
        await using var connection = new SqlConnection(ConnectionString(Name));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT NAME FROM ITEMS WHERE ID = @id", connection);
        command.Parameters.AddWithValue("@id", id);
        return (string?)await command.ExecuteScalarAsync();
    }

    /// <summary>
    /// Rows of <paramref name="sql"/>, read by a separate connection (committed data only), each row as its values
    /// joined by '|'.
    /// </summary>
    public async Task<List<string>> RowsAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString(Name));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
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

    /// <summary>
    /// Tries to update row 1 from another connection with a short lock timeout. False when the row is locked
    /// (SQL Server error 1222), true when the update went through.
    /// </summary>
    public async Task<bool> TryUpdateRowOneAsync(string name)
    {
        await using var connection = new SqlConnection(ConnectionString(Name));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SET LOCK_TIMEOUT 500; UPDATE ITEMS SET NAME = @name WHERE ID = 1", connection);
        command.Parameters.AddWithValue("@name", name);
        try
        {
            await command.ExecuteNonQueryAsync();
            return true;
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await RunOnAsync(
            "master", $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]");
    }

    private static string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(LocalDb.MasterConnectionString) { InitialCatalog = database }.ConnectionString;

    internal static async Task RunOnAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
