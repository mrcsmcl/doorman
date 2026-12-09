using Doorman.Core;

namespace Doorman.Providers.Tests;

public sealed class DatabaseProviderFactoryTests
{
    [Fact]
    public void Get_ReturnsOracleProvider_ForOracle()
    {
        var factory = new DatabaseProviderFactory();

        var provider = factory.Get(DatabaseKind.Oracle);

        Assert.IsType<OracleProvider>(provider);
        Assert.Equal(DatabaseKind.Oracle, provider.Kind);
    }

    [Fact]
    public void Get_ReturnsSqlServerProvider_ForSqlServer()
    {
        var factory = new DatabaseProviderFactory();

        var provider = factory.Get(DatabaseKind.SqlServer);

        Assert.IsType<SqlServerProvider>(provider);
        Assert.Equal(DatabaseKind.SqlServer, provider.Kind);
    }

    [Fact]
    public void Get_ReturnsTheInjectedProviders()
    {
        var oracle = new OracleProvider();
        var sqlServer = new SqlServerProvider();
        var factory = new DatabaseProviderFactory(oracle, sqlServer);

        Assert.Same(oracle, factory.Get(DatabaseKind.Oracle));
        Assert.Same(sqlServer, factory.Get(DatabaseKind.SqlServer));
    }

    [Fact]
    public void Constructor_RejectsProviderWithWrongKind()
    {
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new SqlServerProvider(), new SqlServerProvider()));
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new OracleProvider(), new OracleProvider()));
    }

    [Fact]
    public void Get_RejectsUnknownKind()
    {
        var factory = new DatabaseProviderFactory();

        Assert.Throws<ArgumentOutOfRangeException>(() => factory.Get((DatabaseKind)99));
    }
}
