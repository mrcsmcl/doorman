using Doorman.Core;
using Doorman.Gateway;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

/// <summary>
/// Separate user for writes (phase 3.10): the profiles the gateway hands to each provider for reads and for writes
/// turn into connection strings with the right user. No database and no real tnsnames are used.
/// </summary>
public sealed class WriteCredentialsTests
{
    private const string FakeTnsFolder = @"C:\fake\tns";

    private static string Oracle(ConnectionProfile profile, string? password) =>
        OracleProvider.BuildConnectionString(profile, password, _ => FakeTnsFolder);

    private static ConnectionProfile OracleProfile(bool useWallet) => new()
    {
        Name = "VENDAS_DEV",
        Kind = DatabaseKind.Oracle,
        DataSource = "VENDAS_DEV",
        Username = useWallet ? null : "IA_LEITURA",
        UseWallet = useWallet,
        EncryptedPassword = useWallet ? null : [1],
        WriteUsername = "IA_ESCRITA",
        EncryptedWritePassword = [2],
    };

    private static ConnectionProfile SqlServerProfile(bool windowsLogin) => new()
    {
        Name = "ESTOQUE_HML",
        Kind = DatabaseKind.SqlServer,
        DataSource = "sqlhost",
        Database = "ESTOQUE",
        Username = windowsLogin ? null : "IA_LEITURA",
        UseWindowsAuthentication = windowsLogin,
        EncryptedPassword = windowsLogin ? null : [1],
        WriteUsername = "IA_ESCRITA",
        EncryptedWritePassword = [2],
    };

    [Fact]
    public void Oracle_reads_with_the_main_user_and_writes_with_the_write_user()
    {
        var profile = OracleProfile(useWallet: false);

        var reads = new OracleConnectionStringBuilder(Oracle(ConnectionCredentials.ForReads(profile), "senha-leitura"));
        var writes = new OracleConnectionStringBuilder(Oracle(ConnectionCredentials.ForWrites(profile), "senha-escrita"));

        Assert.Equal("IA_LEITURA", reads.UserID);
        Assert.Equal("senha-leitura", reads.Password);
        Assert.Equal("IA_ESCRITA", writes.UserID);
        Assert.Equal("senha-escrita", writes.Password);
        Assert.Equal(FakeTnsFolder, writes["Tns_Admin"]);
        Assert.Equal("VENDAS_DEV", writes.DataSource);
    }

    [Fact]
    public void Oracle_wallet_reads_stay_on_the_wallet_and_writes_log_in_with_the_write_password()
    {
        var profile = OracleProfile(useWallet: true);

        var reads = new OracleConnectionStringBuilder(Oracle(ConnectionCredentials.ForReads(profile), null));
        var writes = new OracleConnectionStringBuilder(Oracle(ConnectionCredentials.ForWrites(profile), "senha-escrita"));

        Assert.Equal("/", reads.UserID);
        Assert.True(string.IsNullOrEmpty(reads.Password));
        Assert.Equal("IA_ESCRITA", writes.UserID);
        Assert.Equal("senha-escrita", writes.Password);
        Assert.Equal(FakeTnsFolder, writes["Tns_Admin"]);
    }

    [Fact]
    public void Oracle_without_a_write_user_writes_with_the_main_user()
    {
        var profile = OracleProfile(useWallet: false) with { WriteUsername = null, EncryptedWritePassword = null };

        var writes = new OracleConnectionStringBuilder(Oracle(ConnectionCredentials.ForWrites(profile), "senha-leitura"));

        Assert.Equal("IA_LEITURA", writes.UserID);
        Assert.Equal("senha-leitura", writes.Password);
    }

    [Fact]
    public void SqlServer_reads_with_the_main_login_and_writes_with_the_write_login()
    {
        var provider = new SqlServerProvider();
        var profile = SqlServerProfile(windowsLogin: false);

        var reads = new SqlConnectionStringBuilder(provider.BuildConnectionString(ConnectionCredentials.ForReads(profile), "senha-leitura"));
        var writes = new SqlConnectionStringBuilder(provider.BuildConnectionString(ConnectionCredentials.ForWrites(profile), "senha-escrita"));

        Assert.Equal("IA_LEITURA", reads.UserID);
        Assert.Equal("senha-leitura", reads.Password);
        Assert.Equal("IA_ESCRITA", writes.UserID);
        Assert.Equal("senha-escrita", writes.Password);
        Assert.Equal("ESTOQUE", writes.InitialCatalog);
    }

    [Fact]
    public void SqlServer_windows_login_reads_as_windows_and_writes_with_the_write_login()
    {
        var provider = new SqlServerProvider();
        var profile = SqlServerProfile(windowsLogin: true);

        var reads = new SqlConnectionStringBuilder(provider.BuildConnectionString(ConnectionCredentials.ForReads(profile), null));
        var writes = new SqlConnectionStringBuilder(provider.BuildConnectionString(ConnectionCredentials.ForWrites(profile), "senha-escrita"));

        Assert.True(reads.IntegratedSecurity);
        Assert.True(string.IsNullOrEmpty(reads.UserID));
        Assert.False(writes.IntegratedSecurity);
        Assert.Equal("IA_ESCRITA", writes.UserID);
        Assert.Equal("senha-escrita", writes.Password);
    }

    [Fact]
    public void SqlServer_without_a_write_user_writes_as_before()
    {
        var provider = new SqlServerProvider();
        var profile = SqlServerProfile(windowsLogin: true) with { WriteUsername = null, EncryptedWritePassword = null };

        var writes = new SqlConnectionStringBuilder(provider.BuildConnectionString(ConnectionCredentials.ForWrites(profile), null));

        Assert.True(writes.IntegratedSecurity);
        Assert.True(string.IsNullOrEmpty(writes.UserID));
    }
}
