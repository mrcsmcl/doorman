using Doorman.Core;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

/// <summary>Wallet connections. Only fake files in temporary folders are used; no real wallet or database.</summary>
public sealed class OracleWalletTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "doorman-wallet-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static ConnectionProfile Profile(string dataSource, bool useWallet = true, string? user = "ignored") =>
        new()
        {
            Name = "ESTOQUE_HML",
            Kind = DatabaseKind.Oracle,
            DataSource = dataSource,
            Username = user,
            UseWallet = useWallet,
        };

    private string FakeTnsFolder()
    {
        var folder = Path.Combine(_root, "fake-tns");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "tnsnames.ora"),
            "ESTOQUE_HML = (DESCRIPTION = (ADDRESS = (PROTOCOL = TCP)(HOST = db.local)(PORT = 1521))(CONNECT_DATA = (SERVICE_NAME = estoque)))");
        File.WriteAllText(
            Path.Combine(folder, "sqlnet.ora"),
            "WALLET_LOCATION = (SOURCE = (METHOD = FILE)(METHOD_DATA = (DIRECTORY = C:\\fake\\wallet)))\r\nSQLNET.WALLET_OVERRIDE = TRUE\r\n");
        return folder;
    }

    [Fact]
    public void Wallet_uses_slash_user_no_password_and_the_tns_folder()
    {
        var folder = FakeTnsFolder();

        var text = OracleProvider.BuildConnectionString(
            Profile("ESTOQUE_HML"), "must-be-ignored", alias => TnsLocator.FindFolder(alias, [folder]));

        var builder = new OracleConnectionStringBuilder(text);
        Assert.Equal("/", builder.UserID);
        Assert.Equal("ESTOQUE_HML", builder.DataSource);
        Assert.Equal(folder, builder["Tns_Admin"]);
        Assert.True(string.IsNullOrEmpty(builder.Password));
        Assert.DoesNotContain("must-be-ignored", text);
    }

    [Fact]
    public void Wallet_without_a_found_alias_fails_early()
    {
        var folder = FakeTnsFolder();

        Assert.Throws<InvalidOperationException>(() => OracleProvider.BuildConnectionString(
            Profile("OUTRO_APELIDO"), null, alias => TnsLocator.FindFolder(alias, [folder])));
    }

    [Theory]
    [InlineData("db.local:1521/estoque")]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=s)))")]
    public void Wallet_with_a_non_alias_data_source_fails_early(string dataSource) =>
        Assert.Throws<InvalidOperationException>(() => OracleProvider.BuildConnectionString(
            Profile(dataSource), null, _ => throw new InvalidOperationException("must not be searched")));

    [Fact]
    public void Without_wallet_the_user_and_password_are_used()
    {
        var folder = FakeTnsFolder();

        var text = OracleProvider.BuildConnectionString(
            Profile("ESTOQUE_HML", useWallet: false, user: "app"), "secret", alias => TnsLocator.FindFolder(alias, [folder]));

        var builder = new OracleConnectionStringBuilder(text);
        Assert.Equal("app", builder.UserID);
        Assert.Equal("secret", builder.Password);
    }
}
