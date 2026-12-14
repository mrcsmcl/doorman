using Doorman.Core;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

public sealed class ConnectionStringParserTests
{
    private const string Descriptor =
        "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db.local)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=vendas)))";

    [Theory]
    [InlineData("db.local:1521/vendas", "db.local:1521/vendas")]
    [InlineData("//db.local:1521/vendas", "db.local:1521/vendas")]
    [InlineData("db.local/vendas", "db.local/vendas")]
    public void EzConnect(string text, string expected)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.Oracle, parsed.Kind);
        Assert.Equal(expected, parsed.DataSource);
        Assert.Null(parsed.Password);
    }

    [Fact]
    public void Descriptor_on_many_lines_becomes_one_line()
    {
        var parsed = ConnectionStringParser.Parse("(DESCRIPTION =\r\n  (ADDRESS = (PROTOCOL = TCP)(HOST = db.local)(PORT = 1521))\r\n  (CONNECT_DATA = (SERVICE_NAME = vendas)))")!;

        Assert.Equal(DatabaseKind.Oracle, parsed.Kind);
        Assert.Equal(Descriptor, parsed.DataSource);
    }

    [Fact]
    public void Adonet_oracle_with_user_and_password()
    {
        var parsed = ConnectionStringParser.Parse("Data Source=db.local:1521/vendas;User Id=APP;Password=\"s3;cret\";")!;

        Assert.Equal(DatabaseKind.Oracle, parsed.Kind);
        Assert.Equal("db.local:1521/vendas", parsed.DataSource);
        Assert.Equal("APP", parsed.Username);
        Assert.Equal("s3;cret", parsed.Password);
    }

    [Fact]
    public void Adonet_oracle_with_descriptor_alias_wallet_and_options()
    {
        var descriptor = ConnectionStringParser.Parse($"Data Source={Descriptor};User Id=APP;Password=x")!;
        var alias = ConnectionStringParser.Parse("Data Source=VENDAS_DEV;User Id=/;DBA Privilege=SYSDBA;Bogus Key=1")!;

        Assert.Equal(DatabaseKind.Oracle, descriptor.Kind);
        Assert.Equal(Descriptor, descriptor.DataSource);
        Assert.Equal("VENDAS_DEV", alias.DataSource);
        Assert.True(alias.UseWallet);
        Assert.Null(alias.Username);
        Assert.Contains("SYSDBA", alias.ExtraOptions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(alias.IgnoredOptions, o => o.Equals("Bogus Key", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Bogus", alias.ExtraOptions);
    }

    [Fact]
    public void Adonet_sql_server_with_catalog_and_options()
    {
        var parsed = ConnectionStringParser.Parse(
            @"Server=sql.local\INST,1433;Initial Catalog=Vendas;User ID=app;Password=pw;Encrypt=False;TrustServerCertificate=True")!;

        Assert.Equal(DatabaseKind.SqlServer, parsed.Kind);
        Assert.Equal(@"sql.local\INST,1433", parsed.DataSource);
        Assert.Equal("Vendas", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("pw", parsed.Password);
        Assert.False(parsed.UseWindowsAuthentication);
        var options = new SqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(SqlConnectionEncryptOption.Optional, options.Encrypt);
        Assert.True(options.TrustServerCertificate);
    }

    [Theory]
    [InlineData("Data Source=sql.local;Initial Catalog=D;Integrated Security=SSPI")]
    [InlineData("Server=sql.local;Database=D;Trusted_Connection=True;User Id=ignored;Password=ignored")]
    public void Adonet_sql_server_with_windows_authentication_drops_user_and_password(string text)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.SqlServer, parsed.Kind);
        Assert.True(parsed.UseWindowsAuthentication);
        Assert.Null(parsed.Username);
        Assert.Null(parsed.Password);
        Assert.Equal("D", parsed.Database);
    }

    [Theory]
    [InlineData("jdbc:oracle:thin:@//db.local:1521/vendas", "db.local:1521/vendas")]
    [InlineData("jdbc:oracle:thin:@db.local:1521/vendas", "db.local:1521/vendas")]
    [InlineData("jdbc:oracle:thin:@db.local:1522:ESTQ", "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db.local)(PORT=1522))(CONNECT_DATA=(SID=ESTQ)))")]
    [InlineData("jdbc:oracle:thin:@" + Descriptor, Descriptor)]
    [InlineData("jdbc:oracle:thin:@VENDAS_DEV", "VENDAS_DEV")]
    public void Jdbc_oracle(string text, string expected)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.Oracle, parsed.Kind);
        Assert.Equal(expected, parsed.DataSource);
    }

    [Fact]
    public void Jdbc_oracle_with_credentials()
    {
        var parsed = ConnectionStringParser.Parse("jdbc:oracle:thin:app/pw@//db.local:1521/vendas")!;

        Assert.Equal("app", parsed.Username);
        Assert.Equal("pw", parsed.Password);
    }

    [Fact]
    public void Jdbc_sql_server_maps_properties()
    {
        var parsed = ConnectionStringParser.Parse(
            @"jdbc:sqlserver://sql.local\INST:1433;databaseName=Vendas;user=app;password={p;w};encrypt=true;trustServerCertificate=true;loginTimeout=15;unknownThing=1")!;

        Assert.Equal(DatabaseKind.SqlServer, parsed.Kind);
        Assert.Equal(@"sql.local\INST,1433", parsed.DataSource);
        Assert.Equal("Vendas", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("p;w", parsed.Password);
        var options = new SqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.True(options.TrustServerCertificate);
        Assert.Equal(15, options.ConnectTimeout);
        Assert.Contains("unknownThing", parsed.IgnoredOptions);
    }

    [Fact]
    public void Jdbc_sql_server_integrated_security()
    {
        var parsed = ConnectionStringParser.Parse("jdbc:sqlserver://sql.local;databaseName=D;integratedSecurity=true")!;

        Assert.Equal("sql.local", parsed.DataSource);
        Assert.True(parsed.UseWindowsAuthentication);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello world")]
    [InlineData("jdbc:mysql://h/db")]
    [InlineData("(DESCRIPTION=(ADDRESS=")]
    [InlineData("User Id=a;Password=b")]
    public void Unrecognized_text_gives_null(string text) =>
        Assert.Null(ConnectionStringParser.Parse(text));

    [Fact]
    public void The_password_never_shows_in_text_output()
    {
        var parsed = ConnectionStringParser.Parse("Data Source=db.local:1521/vendas;User Id=APP;Password=TopSecret99")!;

        Assert.Equal("TopSecret99", parsed.Password);
        Assert.DoesNotContain("TopSecret99", parsed.ToString());
        Assert.DoesNotContain("TopSecret99", parsed.ExtraOptions);
        Assert.DoesNotContain("TopSecret99", parsed.DataSource);
        Assert.DoesNotContain(parsed.IgnoredOptions, o => o.Contains("TopSecret99"));
    }

    [Fact]
    public void Extra_options_are_applied_by_the_provider_and_user_or_password_keys_are_refused()
    {
        var profile = new ConnectionProfile
        {
            Name = "x", Kind = DatabaseKind.SqlServer, DataSource = "sql.local", Username = "u",
            ExtraOptions = "Encrypt=True;Application Name=Tool",
        };
        var built = new SqlConnectionStringBuilder(new SqlServerProvider().BuildConnectionString(profile, "p"));

        Assert.Equal("Tool", built.ApplicationName);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, built.Encrypt);
        Assert.Throws<InvalidOperationException>(() =>
            new SqlServerProvider().BuildConnectionString(profile with { ExtraOptions = "Password=zzz" }, "p"));
        Assert.Throws<InvalidOperationException>(() =>
            new OracleProvider().BuildConnectionString(
                profile with { Kind = DatabaseKind.Oracle, ExtraOptions = "User Id=zzz" }, "p"));
        var oracle = new OracleConnectionStringBuilder(new OracleProvider().BuildConnectionString(
            profile with { Kind = DatabaseKind.Oracle, ExtraOptions = "Pooling=false" }, "p"));
        Assert.False(oracle.Pooling);
    }
}
