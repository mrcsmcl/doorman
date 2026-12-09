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

    public async Task<long> CountAsync()
    {
        await using var connection = new SqlConnection(ConnectionString(Name));
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT COUNT(*) FROM ITEMS", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await RunOnAsync(
            "master", $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]");
    }

    private static string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(LocalDb.MasterConnectionString) { InitialCatalog = database }.ConnectionString;

    private static async Task RunOnAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
