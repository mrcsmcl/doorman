using Doorman.Core;
using Doorman.Providers;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

public sealed class ConnectionStringTests
{
    private const string TnsDescriptor =
        "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db-host.local)(PORT=1521))" +
        "(CONNECT_DATA=(SERVICE_NAME=MGPROD)))";

    private static ConnectionProfile OracleProfile(string dataSource = "db-host:1521/MGDEV", string? user = "APP") => new()
    {
        Name = "oracle",
        Kind = DatabaseKind.Oracle,
        DataSource = dataSource,
        Username = user,
    };

    private static ConnectionProfile SqlProfile(string? database = null, bool windowsAuth = false, string? user = "sa") => new()
    {
        Name = "sql",
        Kind = DatabaseKind.SqlServer,
        DataSource = @"sql-host\INST,1433",
        Database = database,
        Username = user,
        UseWindowsAuthentication = windowsAuth,
    };

    [Fact]
    public void Oracle_ConnectionString_HasUserPasswordTimeoutAndPooling()
    {
        var provider = new OracleProvider();

        var connectionString = provider.BuildConnectionString(OracleProfile(), "secret");
        var builder = new OracleConnectionStringBuilder(connectionString);

        Assert.Equal("db-host:1521/MGDEV", builder.DataSource);
        Assert.Equal("APP", builder.UserID);
        Assert.Equal("secret", builder.Password);
        Assert.Equal(15, builder.ConnectionTimeout);
        Assert.True(builder.Pooling);
    }

    [Fact]
    public void Oracle_TnsDescriptor_IsKeptIntact()
    {
        var provider = new OracleProvider();

        var connectionString = provider.BuildConnectionString(OracleProfile(TnsDescriptor), "x");
        var builder = new OracleConnectionStringBuilder(connectionString);

        Assert.Equal(TnsDescriptor, builder.DataSource);
    }

    [Fact]
    public void Oracle_PasswordWithSemicolonAndEquals_RoundTrips()
    {
        const string password = "p;a=s'\"s";
        var provider = new OracleProvider();

        var connectionString = provider.BuildConnectionString(OracleProfile(), password);
        var builder = new OracleConnectionStringBuilder(connectionString);

        Assert.Equal(password, builder.Password);
        Assert.Equal("APP", builder.UserID);
    }

    [Fact]
    public void SqlServer_UserAndPassword_AreSetWithoutWindowsAuth()
    {
        var provider = new SqlServerProvider();

        var connectionString = provider.BuildConnectionString(SqlProfile(), "secret");
        var builder = new SqlConnectionStringBuilder(connectionString);

        Assert.Equal(@"sql-host\INST,1433", builder.DataSource);
        Assert.Equal("sa", builder.UserID);
        Assert.Equal("secret", builder.Password);
        Assert.False(builder.IntegratedSecurity);
        Assert.Equal("Doorman", builder.ApplicationName);
        Assert.Equal(15, builder.ConnectTimeout);
        Assert.Equal(SqlConnectionEncryptOption.Optional, builder.Encrypt);
        Assert.True(builder.TrustServerCertificate);
    }

    [Fact]
    public void SqlServer_WindowsAuth_HasNoPasswordAndUsesIntegratedSecurity()
    {
        var provider = new SqlServerProvider();

        var connectionString = provider.BuildConnectionString(SqlProfile(windowsAuth: true, user: "ignored"), "secret");
        var builder = new SqlConnectionStringBuilder(connectionString);

        Assert.True(builder.IntegratedSecurity);
        Assert.Equal(string.Empty, builder.Password);
        Assert.Equal(string.Empty, builder.UserID);
        Assert.DoesNotContain("secret", connectionString, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlServer_DatabaseIsSetWhenGiven()
    {
        var provider = new SqlServerProvider();

        var builder = new SqlConnectionStringBuilder(provider.BuildConnectionString(SqlProfile(database: "Vendas"), "x"));

        Assert.Equal("Vendas", builder.InitialCatalog);
    }

    [Fact]
    public void SqlServer_DatabaseIsOmittedWhenNotGiven()
    {
        var provider = new SqlServerProvider();

        var builder = new SqlConnectionStringBuilder(provider.BuildConnectionString(SqlProfile(database: null), "x"));

        Assert.Equal(string.Empty, builder.InitialCatalog);
    }

    [Fact]
    public void SqlServer_PasswordWithSemicolonAndEquals_RoundTrips()
    {
        const string password = "a;b=c;;d==";
        var provider = new SqlServerProvider();

        var builder = new SqlConnectionStringBuilder(provider.BuildConnectionString(SqlProfile(), password));

        Assert.Equal(password, builder.Password);
        Assert.Equal("sa", builder.UserID);
    }
}
