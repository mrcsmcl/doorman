using Doorman.Core;
using Npgsql;

namespace Doorman.Providers.Tests;

/// <summary>Pasting a PostgreSQL connection string: URI, libpq keywords, Npgsql ADO.NET and JDBC.</summary>
public sealed class ConnectionStringParserPostgreSqlTests
{
    [Fact]
    public void Uri_with_everything()
    {
        var parsed = ConnectionStringParser.Parse(
            "postgresql://app:p%40ss%3Bw@db.local:5433/sales?sslmode=verify-full&application_name=x&connect_timeout=10")!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal("db.local:5433", parsed.DataSource);
        Assert.Equal("sales", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("p@ss;w", parsed.Password);
        Assert.False(parsed.UseWindowsAuthentication);
        Assert.False(parsed.UseWallet);

        var extras = new NpgsqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(SslMode.VerifyFull, extras.SslMode);
        Assert.Equal(10, extras.Timeout);
        Assert.Empty(parsed.IgnoredOptions);
    }

    [Theory]
    [InlineData("postgres://db.local/sales", "db.local", "sales")]
    [InlineData("postgresql://db.local", "db.local", null)]
    [InlineData("postgresql://", "localhost", null)]
    [InlineData("postgresql:///sales?host=db.local&port=6000", "db.local:6000", "sales")]
    [InlineData("postgresql://h1:5432,h2:5433/sales", "h1:5432,h2:5433", "sales")]
    [InlineData("postgresql://[::1]:5432/sales", "[::1]:5432", "sales")]
    [InlineData("POSTGRESQL://db.local/My%20Db", "db.local", "My Db")]
    public void Uri_hosts_and_database(string text, string dataSource, string? database)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal(dataSource, parsed.DataSource);
        Assert.Equal(database, parsed.Database);
        Assert.Null(parsed.Username);
        Assert.Null(parsed.Password);
    }

    [Fact]
    public void Uri_options_without_an_npgsql_equivalent_or_that_keep_secrets_are_ignored_by_name()
    {
        var parsed = ConnectionStringParser.Parse(
            "postgresql://db.local/sales?passfile=C%3A%5Csecret&sslpassword=hunter2&fallback_application_name=y")!;

        Assert.Equal(string.Empty, parsed.ExtraOptions);
        Assert.Equal(["passfile", "sslpassword", "fallback_application_name"], parsed.IgnoredOptions);
        Assert.DoesNotContain("hunter2", string.Join(",", parsed.IgnoredOptions));
        Assert.DoesNotContain("hunter2", parsed.ToString());
    }

    [Fact]
    public void Password_is_never_printed()
    {
        var parsed = ConnectionStringParser.Parse("postgresql://app:hunter2@db.local/sales")!;

        Assert.Equal("hunter2", parsed.Password);
        Assert.DoesNotContain("hunter2", parsed.ToString());
    }

    [Fact]
    public void Libpq_keyword_form()
    {
        var parsed = ConnectionStringParser.Parse(
            "host=db.local port=5433 dbname=sales user=app password='it\\'s secret' sslmode=require options='-c search_path=x'")!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal("db.local:5433", parsed.DataSource);
        Assert.Equal("sales", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("it's secret", parsed.Password);
        var extras = new NpgsqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(SslMode.Require, extras.SslMode);
        Assert.Equal("-c search_path=x", extras.Options);
    }

    [Theory]
    [InlineData("host=h1,h2 port=5432,5433 dbname=d", "h1:5432,h2:5433")]
    [InlineData("host=h1,h2 port=6000", "h1:6000,h2:6000")]
    [InlineData("hostaddr=10.0.0.5 dbname=d", "10.0.0.5")]
    [InlineData("dbname=d", "localhost")]
    public void Libpq_hosts(string text, string dataSource)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal(dataSource, parsed.DataSource);
    }

    [Fact]
    public void Npgsql_adonet_form()
    {
        var parsed = ConnectionStringParser.Parse(
            "Host=db.local;Port=5433;Database=sales;Username=app;Password=\"s3;cret\";SSL Mode=Require;Search Path=x;Bogus=1")!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal("db.local:5433", parsed.DataSource);
        Assert.Equal("sales", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("s3;cret", parsed.Password);
        var extras = new NpgsqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(SslMode.Require, extras.SslMode);
        Assert.Equal("x", extras.SearchPath);
        Assert.Equal(["bogus"], parsed.IgnoredOptions);
    }

    [Fact]
    public void Server_with_port_is_postgresql_not_sql_server()
    {
        var parsed = ConnectionStringParser.Parse("Server=db.local;Port=5432;Database=sales;User Id=app;Password=x")!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal("db.local:5432", parsed.DataSource);
        Assert.Equal("app", parsed.Username);
    }

    [Fact]
    public void Jdbc_postgresql()
    {
        var parsed = ConnectionStringParser.Parse(
            "jdbc:postgresql://db.local:5433/sales?user=app&password=x&ssl=true&currentSchema=reports")!;

        Assert.Equal(DatabaseKind.PostgreSql, parsed.Kind);
        Assert.Equal("db.local:5433", parsed.DataSource);
        Assert.Equal("sales", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("x", parsed.Password);
        var extras = new NpgsqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(SslMode.Require, extras.SslMode);
        Assert.Equal("reports", extras.SearchPath);
    }

    [Theory]
    [InlineData("Data Source=db.local:1521/vendas;User Id=APP;Password=x", DatabaseKind.Oracle)]
    [InlineData("Server=sql01;Database=vendas;User Id=sa;Password=x", DatabaseKind.SqlServer)]
    [InlineData("Server=sql01\\INST;Integrated Security=true", DatabaseKind.SqlServer)]
    [InlineData("db.local:1521/vendas", DatabaseKind.Oracle)]
    public void Oracle_and_sql_server_strings_are_not_taken_for_postgresql(string text, DatabaseKind kind) =>
        Assert.Equal(kind, ConnectionStringParser.Parse(text)!.Kind);

    [Theory]
    [InlineData("host")]
    [InlineData("user=app")]
    [InlineData("user=app password=x")]
    public void Keyword_text_without_an_address_or_database_is_not_a_connection(string text) =>
        Assert.Null(ConnectionStringParser.Parse(text));
}
