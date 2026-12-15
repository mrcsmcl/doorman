using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Separate user for writes (phase 3.10) end to end on LocalDB: the real gateway, analyzer and SQL Server provider,
/// with a reader login (db_datareader) as the main user and a writer login (db_datawriter) as the write user.
/// SUSER_SNAME() shows which login ran each statement. Oracle has no database here.
/// </summary>
public sealed class SqlServerWriteUserLocalDbTests
{
    private static readonly ClientContext Client = new() { ClientId = Guid.NewGuid(), Name = "Claude Code" };

    private static ConnectionProfile Profile(TempDatabase db, SqlLoginPair logins, FakeVault vault) => new()
    {
        Name = "LOCALDB_TEST",
        Kind = DatabaseKind.SqlServer,
        DataSource = LocalDb.Instance,
        Database = db.Name,
        Username = logins.Reader,
        EncryptedPassword = vault.Encrypt(logins.ReaderPassword),
        WriteUsername = logins.Writer,
        EncryptedWritePassword = vault.Encrypt(logins.WriterPassword),
        IsEnabled = true,
        Permissions = PermissionSet.ReadOnly
            .With(SqlPermission.Insert, new PermissionRule(true, false))
            .With(SqlPermission.Update, new PermissionRule(true, true)),
        Rules = new ConnectionRules { PreviewWritesBeforeApproval = true },
    };

    [LocalDbSqlLoginFact]
    public async Task Reads_run_as_the_main_login_and_writes_as_the_write_login()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var logins = await SqlLoginPair.CreateAsync(db);
        var harness = new GatewayHarness();
        harness.Connections.Add(Profile(db, logins, harness.Vault));

        var read = await harness.Gateway.RunQueryAsync(Client, "LOCALDB_TEST", "SELECT SUSER_SNAME() AS WHO", null, default);
        var readThroughExecute = await harness.Gateway.ExecuteSqlAsync(
            Client, "LOCALDB_TEST", "SELECT SUSER_SNAME() AS WHO", null, default);
        var insert = await harness.Gateway.ExecuteSqlAsync(
            Client, "LOCALDB_TEST", "INSERT INTO ITEMS (ID, NAME) VALUES (4, SUSER_SNAME())", null, default);

        Assert.Equal(logins.Reader, read.Value!.Rows[0][0]);
        Assert.Equal(logins.Reader, readThroughExecute.Value!.Statements[0].Result!.Rows[0][0]);
        Assert.True(insert.IsSuccess, insert.Message);
        Assert.True(insert.Value!.Committed);
        Assert.Equal(logins.Writer, await db.NameAsync(4));
    }

    [LocalDbSqlLoginFact]
    public async Task The_write_preview_runs_as_the_write_login()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var logins = await SqlLoginPair.CreateAsync(db);
        var harness = new GatewayHarness();
        harness.Connections.Add(Profile(db, logins, harness.Vault));
        var requested = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Approvals.Requested += (_, request) => requested.TrySetResult(request);

        var pending = harness.Gateway.ExecuteSqlAsync(
            Client, "LOCALDB_TEST", "UPDATE ITEMS SET NAME = SUSER_SNAME() WHERE ID = 1", null, default);
        var approval = await requested.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(1, approval.PreviewAffectedRows);
        harness.Approvals.Resolve(approval.Id, approved: true);
        var result = await pending;

        Assert.True(result.IsSuccess, result.Message);
        Assert.True(result.Value!.Committed);
        Assert.Equal(logins.Writer, await db.NameAsync(1));
    }

    [LocalDbSqlLoginFact]
    public async Task Saved_queries_read_as_the_main_login_and_write_as_the_write_login()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var logins = await SqlLoginPair.CreateAsync(db);
        var harness = new GatewayHarness();
        var profile = Profile(db, logins, harness.Vault);
        harness.Connections.Add(profile);
        SavedQueryParameter id = new() { Name = "id", Type = SavedQueryParameterType.Number };
        harness.SavedQueries.Save(new SavedQuery
        {
            Name = "QUEM_LE",
            ConnectionId = profile.Id,
            Sql = "SELECT NAME, SUSER_SNAME() AS WHO FROM ITEMS WHERE ID = @id",
            Parameters = [id],
        });
        harness.SavedQueries.Save(new SavedQuery
        {
            Name = "QUEM_GRAVA",
            ConnectionId = profile.Id,
            Sql = "INSERT INTO ITEMS (ID, NAME) VALUES (@id, SUSER_SNAME())",
            Parameters = [id],
        });

        var read = await harness.Gateway.RunSavedQueryAsync(
            Client, "QUEM_LE", new Dictionary<string, object?> { ["id"] = 2L }, default);
        var write = await harness.Gateway.RunSavedQueryAsync(
            Client, "QUEM_GRAVA", new Dictionary<string, object?> { ["id"] = 5L }, default);

        Assert.True(read.IsSuccess, read.Message);
        Assert.Equal(logins.Reader, read.Value!.Statements[0].Result!.Rows[0][1]);
        Assert.True(write.IsSuccess, write.Message);
        Assert.Equal(logins.Writer, await db.NameAsync(5));
    }

    [LocalDbSqlLoginFact]
    public async Task Without_the_write_user_the_read_login_is_refused_and_the_privilege_check_tells_them_apart()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var logins = await SqlLoginPair.CreateAsync(db);
        var harness = new GatewayHarness();
        var profile = Profile(db, logins, harness.Vault);
        harness.Connections.Add(profile with { WriteUsername = null, EncryptedWritePassword = null });
        var provider = new SqlServerProvider();

        var insert = await harness.Gateway.ExecuteSqlAsync(
            Client, "LOCALDB_TEST", "INSERT INTO ITEMS (ID, NAME) VALUES (6, N'x')", null, default);
        var reader = await provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForReads(profile), logins.ReaderPassword, CancellationToken.None);
        var writer = await provider.CheckPrivilegesAsync(
            ConnectionCredentials.ForWrites(profile), logins.WriterPassword, CancellationToken.None);

        Assert.Equal(BlockReason.DatabaseError, insert.Reason);
        Assert.Null(await db.NameAsync(6));
        Assert.False(reader.CanWrite);
        Assert.Empty(reader.Findings);
        Assert.True(writer.CanWrite);
        Assert.Contains("database role db_datawriter", writer.Findings);
    }

    /// <summary>The real gateway, analyzer and SQL Server provider, with in-memory storage.</summary>
    private sealed class GatewayHarness
    {
        public GatewayHarness()
        {
            Approvals = new ApprovalBroker(TimeProvider.System);
            Gateway = new QueryGateway(
                Vault,
                new GatewayControl(),
                Connections,
                new SqlAnalyzer(),
                new SqlServerOnly(),
                Approvals,
                new ActivityMonitor(TimeProvider.System),
                new FakeHistory(),
                SavedQueries,
                new FakeSettings(),
                TimeProvider.System,
                NullLogger<QueryGateway>.Instance);
        }

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public FakeSavedQueries SavedQueries { get; } = new();

        public ApprovalBroker Approvals { get; }

        public QueryGateway Gateway { get; }
    }

    private sealed class SqlServerOnly : IDatabaseProviderFactory
    {
        private readonly SqlServerProvider _provider = new();

        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.SqlServer];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.SqlServer ? _provider : throw new NotSupportedException();
    }
}

/// <summary>Marks a test that needs LocalDB with SQL logins (mixed mode); skipped (not failed) otherwise.</summary>
public sealed class LocalDbSqlLoginFactAttribute : FactAttribute
{
    private static readonly bool SqlLoginsAvailable = Probe();

    public LocalDbSqlLoginFactAttribute()
    {
        if (!SqlLoginsAvailable)
        {
            Skip = "SQL Server LocalDB (MSSQLLocalDB) with SQL logins is not available.";
        }
    }

    private static bool Probe()
    {
        if (!LocalDb.IsAvailable)
        {
            return false;
        }

        try
        {
            using var connection = new SqlConnection(LocalDb.MasterConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('IsIntegratedSecurityOnly') AS INT)", connection);
            return Convert.ToInt32(command.ExecuteScalar()) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// Two throw-away SQL logins for one <see cref="TempDatabase"/>: a reader (db_datareader) and a writer (db_datareader
/// and db_datawriter), with random names and passwords. Disposing drops both logins.
/// </summary>
internal sealed class SqlLoginPair : IAsyncDisposable
{
    private SqlLoginPair(string suffix)
    {
        Reader = "doorman_it_r_" + suffix;
        Writer = "doorman_it_w_" + suffix;
        ReaderPassword = "Rd!" + Guid.NewGuid().ToString("N");
        WriterPassword = "Wr!" + Guid.NewGuid().ToString("N");
    }

    public string Reader { get; }

    public string ReaderPassword { get; }

    public string Writer { get; }

    public string WriterPassword { get; }

    public static async Task<SqlLoginPair> CreateAsync(TempDatabase db)
    {
        var pair = new SqlLoginPair(Guid.NewGuid().ToString("N")[..12]);
        try
        {
            await TempDatabase.RunOnAsync(
                "master",
                $"CREATE LOGIN [{pair.Reader}] WITH PASSWORD = N'{pair.ReaderPassword}', CHECK_POLICY = OFF;" +
                $"CREATE LOGIN [{pair.Writer}] WITH PASSWORD = N'{pair.WriterPassword}', CHECK_POLICY = OFF;");
            await db.RunAsync(
                $"CREATE USER [{pair.Reader}] FOR LOGIN [{pair.Reader}];" +
                $"ALTER ROLE db_datareader ADD MEMBER [{pair.Reader}];" +
                $"CREATE USER [{pair.Writer}] FOR LOGIN [{pair.Writer}];" +
                $"ALTER ROLE db_datareader ADD MEMBER [{pair.Writer}];" +
                $"ALTER ROLE db_datawriter ADD MEMBER [{pair.Writer}];");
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
        SqlConnection.ClearAllPools();
        foreach (var login in new[] { Reader, Writer })
        {
            // Sessions left by the pools would keep DROP LOGIN from working.
            await TempDatabase.RunOnAsync(
                "master",
                "DECLARE @kill NVARCHAR(MAX) = N'';" +
                "SELECT @kill += N'KILL ' + CAST(session_id AS NVARCHAR(10)) + N';' FROM sys.dm_exec_sessions " +
                $"WHERE login_name = N'{login}';" +
                "EXEC (@kill);" +
                $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];");
        }
    }
}
