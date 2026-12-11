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
    public void SupportedKinds_ListsOnlyTheRegisteredProviders()
    {
        var factory = new DatabaseProviderFactory();

        Assert.Equal(
            [DatabaseKind.Oracle, DatabaseKind.SqlServer],
            factory.SupportedKinds.OrderBy(kind => kind).ToArray());
    }

    [Theory]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.MySql)]
    public void Get_RejectsKindsWithoutProvider(DatabaseKind kind)
    {
        var factory = new DatabaseProviderFactory();

        Assert.DoesNotContain(kind, factory.SupportedKinds);
        Assert.Throws<ArgumentOutOfRangeException>(() => factory.Get(kind));
    }

    [Fact]
    public void Get_RejectsUnknownKind()
    {
        var factory = new DatabaseProviderFactory();

        Assert.Throws<ArgumentOutOfRangeException>(() => factory.Get((DatabaseKind)99));
    }
}
