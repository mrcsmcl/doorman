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
    public void Get_ReturnsPostgreSqlProvider_ForPostgreSql()
    {
        var factory = new DatabaseProviderFactory();

        var provider = factory.Get(DatabaseKind.PostgreSql);

        Assert.IsType<PostgreSqlProvider>(provider);
        Assert.Equal(DatabaseKind.PostgreSql, provider.Kind);
    }

    [Fact]
    public void Get_ReturnsTheInjectedProviders()
    {
        var oracle = new OracleProvider();
        var sqlServer = new SqlServerProvider();
        var postgreSql = new PostgreSqlProvider();
        var mySql = new MySqlProvider();
        var factory = new DatabaseProviderFactory(oracle, sqlServer, postgreSql, mySql);

        Assert.Same(oracle, factory.Get(DatabaseKind.Oracle));
        Assert.Same(sqlServer, factory.Get(DatabaseKind.SqlServer));
        Assert.Same(postgreSql, factory.Get(DatabaseKind.PostgreSql));
        Assert.Same(mySql, factory.Get(DatabaseKind.MySql));
    }

    [Fact]
    public void Constructor_RejectsProviderWithWrongKind()
    {
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new SqlServerProvider(), new SqlServerProvider(), new PostgreSqlProvider(), new MySqlProvider()));
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new OracleProvider(), new OracleProvider(), new PostgreSqlProvider(), new MySqlProvider()));
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new OracleProvider(), new SqlServerProvider(), new SqlServerProvider(), new MySqlProvider()));
        Assert.Throws<ArgumentException>(() =>
            new DatabaseProviderFactory(new OracleProvider(), new SqlServerProvider(), new PostgreSqlProvider(), new SqlServerProvider()));
    }

    [Fact]
    public void SupportedKinds_ListsOnlyTheRegisteredProviders()
    {
        var factory = new DatabaseProviderFactory();

        Assert.Equal(
            [DatabaseKind.Oracle, DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.MySql],
            factory.SupportedKinds.OrderBy(kind => kind).ToArray());
    }

    [Fact]
    public void Get_RejectsUnknownKind()
    {
        var factory = new DatabaseProviderFactory();

        Assert.Throws<ArgumentOutOfRangeException>(() => factory.Get((DatabaseKind)99));
    }
}
