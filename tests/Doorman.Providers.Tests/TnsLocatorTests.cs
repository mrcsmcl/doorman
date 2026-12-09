using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

public sealed class TnsLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "doorman-tns-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("PRODDB", true)]
    [InlineData("prod_db.world", true)]
    [InlineData("dbhost:1521/SERVICE", false)]
    [InlineData("//dbhost:1521/SERVICE", false)]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=s)))", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    public void IsAlias_recognizes_bare_aliases(string dataSource, bool expected) =>
        Assert.Equal(expected, TnsLocator.IsAlias(dataSource));

    [Fact]
    public void ReadAliases_finds_top_level_names_and_skips_ifile()
    {
        const string content = """
            # comment = not an alias
            PRODDB =
              (DESCRIPTION =
                (ADDRESS = (PROTOCOL = TCP)(HOST = h1)(PORT = 1521))
                (CONNECT_DATA = (SERVICE_NAME = prod)))

            DEV1, DEV2 = (DESCRIPTION = (ADDRESS = (PROTOCOL = TCP)(HOST = h2)(PORT = 1521))(CONNECT_DATA = (SID = dev)))
            IFILE = C:\other\tnsnames.ora
            REPORTS.WORLD=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h3)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=rep)))
            """;

        Assert.Equal(new[] { "PRODDB", "DEV1", "DEV2", "REPORTS.WORLD" }, TnsLocator.ReadAliases(content));
        Assert.True(TnsLocator.DefinesAlias(content, "reports"));
        Assert.True(TnsLocator.DefinesAlias(content, "dev2"));
        Assert.False(TnsLocator.DefinesAlias(content, "HOST"));
        Assert.False(TnsLocator.DefinesAlias(content, "comment"));
    }

    [Fact]
    public void FindFolder_returns_the_first_folder_that_defines_the_alias()
    {
        var first = CreateFolder("a", "OTHER = (DESCRIPTION = (ADDRESS = (HOST = x)))");
        var second = CreateFolder("b", "PRODDB = (DESCRIPTION = (ADDRESS = (HOST = y)))");
        var third = CreateFolder("c", "PRODDB = (DESCRIPTION = (ADDRESS = (HOST = z)))");
        var missing = Path.Combine(_root, "missing");

        Assert.Equal(second, TnsLocator.FindFolder("proddb", [missing, first, second, third]));
        Assert.Null(TnsLocator.FindFolder("NOPE", [first, second]));
    }

    [Fact]
    public void Oracle_connection_string_accepts_the_tns_admin_attribute()
    {
        var builder = new OracleConnectionStringBuilder { DataSource = "PRODDB" };
        builder["Tns_Admin"] = @"C:\tns";

        Assert.Contains("C:\\tns", builder.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    private string CreateFolder(string name, string content)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "tnsnames.ora"), content);
        return folder;
    }
}
