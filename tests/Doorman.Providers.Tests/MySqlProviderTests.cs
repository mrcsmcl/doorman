using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers.Tests;

/// <summary>MySQL provider without a server: connection string, statement rules, plans, grants, names and values.</summary>
public sealed class MySqlProviderTests
{
    private static readonly MySqlProvider Provider = new();

    private static ConnectionProfile Profile(string dataSource, string extras = "") => new()
    {
        Name = "VENDAS_DEV",
        Kind = DatabaseKind.MySql,
        DataSource = dataSource,
        Database = "sales",
        Username = "app",
        ExtraOptions = extras,
    };

    [Theory]
    [InlineData("db.local", "db.local", 3306u)]
    [InlineData("db.local:3307", "db.local", 3307u)]
    [InlineData("[::1]:3307", "::1", 3307u)]
    [InlineData("::1", "::1", 3306u)]
    [InlineData("h1:3307, h2:3307", "h1,h2", 3307u)]
    public void The_address_is_a_host_with_an_optional_port(string dataSource, string server, uint port)
    {
        var builder = new MySqlConnectionStringBuilder(Provider.BuildConnectionString(Profile(dataSource), "p;w"));

        Assert.Equal(server, builder.Server);
        Assert.Equal(port, builder.Port);
        Assert.Equal("sales", builder.Database);
        Assert.Equal("app", builder.UserID);
        Assert.Equal("p;w", builder.Password);
    }

    [Theory]
    [InlineData("h1:3306,h2:3307")]
    [InlineData("h1:x")]
    [InlineData("h1:70000")]
    public void A_bad_address_is_refused(string dataSource) =>
        Assert.Throws<InvalidOperationException>(() => Provider.BuildConnectionString(Profile(dataSource), null));

    [Fact]
    public void The_options_the_rules_rely_on_are_fixed()
    {
        var builder = new MySqlConnectionStringBuilder(
            Provider.BuildConnectionString(Profile("db.local", "SSL Mode=VerifyFull;Connection Timeout=5"), null));

        Assert.False(builder.AllowLoadLocalInfile);
        Assert.False(builder.NoBackslashEscapes);
        Assert.False(builder.IgnorePrepare);
        Assert.False(builder.UseAffectedRows);
        Assert.True(builder.ConnectionReset);
        Assert.Equal(MySqlSslMode.VerifyFull, builder.SslMode);
        Assert.Equal(5u, builder.ConnectionTimeout);
        Assert.Equal("Doorman", builder.ApplicationName);
    }

    [Theory]
    [InlineData("AllowLoadLocalInfile=true")]
    [InlineData("Allow User Variables=true")]
    [InlineData("IgnorePrepare=true")]
    [InlineData("No Backslash Escapes=true")]
    [InlineData("ConnectionReset=false")]
    [InlineData("UseAffectedRows=true")]
    [InlineData("Certificate Password=x")]
    [InlineData("Server=other")]
    [InlineData("Port=1")]
    [InlineData("Pwd=x")]
    public void They_cannot_be_changed_by_the_extra_options(string extras) =>
        Assert.Throws<InvalidOperationException>(() => Provider.BuildConnectionString(Profile("db.local", extras), null));

    [Fact]
    public void The_session_reads_strings_like_the_analyzer()
    {
        foreach (var mode in new[] { "ANSI_QUOTES", "NO_BACKSLASH_ESCAPES", "IGNORE_SPACE", "ANSI" })
        {
            Assert.DoesNotContain(mode, MySqlProvider.SessionStatement);
        }

        Assert.StartsWith("SET SESSION sql_mode = '", MySqlProvider.SessionStatement);
    }

    // ---- statements ----

    [Fact]
    public void Parameters_become_placeholders_and_comments_a_blank()
    {
        var (text, values) = MySqlStatements.Rewrite(
            "SELECT '@id', `@id`, \"it\\\"s @id\", @@version # @id ;\nFROM t /* ;\n@id **/ WHERE a = @id AND b=@Name OR c = @id -- ;",
            new Dictionary<string, object?> { ["ID"] = 1L, ["name"] = "x' OR 1=1" });

        Assert.Equal("SELECT '@id', `@id`, \"it\\\"s @id\", @@version  \nFROM t  \n WHERE a = ? AND b=? OR c = ?  ", text);
        Assert.Equal([1L, "x' OR 1=1", 1L], values);
    }

    [Theory]
    [InlineData("SELECT 1; DROP TABLE t")]
    [InlineData("SELECT 1 /*! ; DROP TABLE t */")]
    [InlineData("SELECT 1 /*+ SET_VAR(sql_mode='') */")]
    [InlineData("SELECT 1 /*M! , 2 */")]
    [InlineData("SELECT 'a\\'; DROP TABLE t")]
    [InlineData("SELECT * FROM t WHERE a = @missing")]
    public void Text_that_could_hold_more_than_the_statement_is_not_sent(string sql) =>
        Assert.Throws<MySqlRefusalException>(() => MySqlStatements.Rewrite(sql, new Dictionary<string, object?>()));

    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("/* c */ -- d\n with x AS (SELECT 1) SELECT * FROM x", true)]
    [InlineData("call p()", true)]
    [InlineData("REPLACE INTO t VALUES (1)", true)]
    [InlineData("CREATE TABLE t (a INT)", false)]
    [InlineData("(SELECT 1)", true)]
    public void Everything_but_ddl_is_prepared(string sql, bool prepared) =>
        Assert.Equal(prepared, MySqlStatements.IsPrepared(sql));

    [Fact]
    public void Ddl_may_name_an_account_but_not_hold_two_statements()
    {
        MySqlStatements.RequireSingleStatement("CREATE DEFINER = `u`@`h` VIEW v AS SELECT ';' FROM t -- ;");
        Assert.Throws<MySqlRefusalException>(() => MySqlStatements.RequireSingleStatement("DROP TABLE a; DROP TABLE b"));
    }

    [Theory]
    [InlineData("SELECT @a, @b, @A # @c\n, '@d', `@e`, @@f, 'u'@h", "a,b")]
    [InlineData("SELECT 1; SELECT @a", "a")]
    [InlineData("SELECT 5--@a", "a")]
    public void Referenced_parameters(string sql, string names) =>
        Assert.Equal(names.Split(','), SqlParameterScanner.FindReferenced(sql, DatabaseKind.MySql));

    // ---- plans ----

    [Theory]
    [InlineData("-> Limit: 5 row(s)  (cost=0.35 rows=1)\n    -> Table scan on t  (cost=0.35 rows=900)", 1L)]
    [InlineData("-> Aggregate: count(0)\n    -> Table scan on t  (cost=10..250 rows=1.5e+6)", 1500000L)]
    [InlineData("-> Rows fetched before execution  (cost=0..0 rows=1)", 1L)]
    [InlineData("-> Insert into t", null)]
    public void Tree_estimate(string tree, long? rows) => Assert.Equal(rows, MySqlProvider.ParseTreeRows(tree));

    [Fact]
    public void Table_estimate_multiplies_the_tables_of_each_select()
    {
        string[] columns = ["id", "select_type", "table", "rows", "filtered", "Extra"];

        Assert.Equal(107, MySqlProvider.ParseTableRows(columns,
        [
            ["1", "PRIMARY", "a", "20", "50.00", null],
            ["1", "PRIMARY", "b", "10", "100.00", null],
            ["2", "SUBQUERY", "c", "5000", "100.00", null],
            ["3", "UNION", "d", "7", "100.00", null],
            [null, "UNION RESULT", "<union1,3>", null, null, null],
        ]));
        Assert.Equal(12, MySqlProvider.ParseTableRows(["id", "select_type", "table", "rows"], [["1", "SIMPLE", "a", "12"]]));
        Assert.Equal(1, MySqlProvider.ParseTableRows(columns, [["1", "SIMPLE", null, null, null, "No tables used"]]));
        Assert.Null(MySqlProvider.ParseTableRows(columns, [["1", "DELETE", null, null, null, "Deleting all rows"]]));
        Assert.Null(MySqlProvider.ParseTableRows(["EXPLAIN"], [["x"]]));
    }

    // ---- grants ----

    [Theory]
    [InlineData("GRANT USAGE ON *.* TO `u`@`%`", null)]
    [InlineData("GRANT SELECT (`a`, `b`), SHOW VIEW ON `sales`.`t` TO `u`@`%`", null)]
    [InlineData("GRANT `role`@`%` TO `u`@`%`", null)]
    [InlineData("GRANT SELECT, INSERT, UPDATE (`a`, `b`) ON `sales`.* TO `u`@`%`", "privilege INSERT, UPDATE on `sales`.*")]
    [InlineData("GRANT ALL PRIVILEGES ON *.* TO 'root'@'%' IDENTIFIED BY PASSWORD '*ABCDEF' WITH GRANT OPTION", "privilege ALL PRIVILEGES, GRANT OPTION on *.*")]
    [InlineData("GRANT SYSTEM_VARIABLES_ADMIN ON *.* TO `u`@`%`", "privilege SYSTEM_VARIABLES_ADMIN on *.*")]
    public void Write_privileges_of_a_grant(string grant, string? finding) =>
        Assert.Equal(finding, MySqlProvider.WritePrivileges(grant));

    // ---- names, values and errors ----

    [Theory]
    [InlineData("Sales.Orders", "Sales", "Orders")]
    [InlineData("`db.x`.`a``b`", "db.x", "a`b")]
    [InlineData("a\"b", null, "a\"b")]
    public void Names_use_backticks_and_keep_their_case(string text, string? schema, string name) =>
        Assert.Equal(new TableName(schema, name), TableNameParser.Parse(text, DatabaseKind.MySql));

    [Theory]
    [InlineData("a.b.c")]
    [InlineData("`a")]
    [InlineData("a`b")]
    public void Bad_names_are_refused(string text) =>
        Assert.Throws<ArgumentException>(() => TableNameParser.Parse(text, DatabaseKind.MySql));

    [Fact]
    public void Names_are_quoted_with_doubled_backticks() =>
        Assert.Equal("`a``; DROP`.`t`", MySqlNames.QuoteQualified("a`; DROP", "t"));

    [Fact]
    public void Values_dotnet_cannot_hold_become_text()
    {
        Assert.Equal("0000-00-00", MySqlValues.Normalize(default(MySqlDateTime)));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), MySqlValues.Normalize(new MySqlDateTime(2026, 1, 2, 3, 4, 5, 0)));
        Assert.Equal("[1,2.5]", MySqlValues.Normalize(new ReadOnlyMemory<float>([1f, 2.5f])));
        Assert.Equal(5L, MySqlValues.Normalize((sbyte)5));
        Assert.Equal("<binary 2 bytes>", MySqlValues.Normalize(new byte[2]));
    }

    [Theory]
    [InlineData("You have an error in your SQL syntax; ... near 'x' at line 3", 3)]
    [InlineData("Table 'a' doesn't exist", null)]
    public void The_line_of_a_syntax_error(string message, int? line) =>
        Assert.Equal(line, DatabaseErrorData.MySqlLineOf(message));

    // ---- paste ----

    [Fact]
    public void Uri_with_everything()
    {
        var parsed = ConnectionStringParser.Parse(
            "mysql://app:p%40ss%3Bw@db.local:3307/sales?ssl-mode=VERIFY_IDENTITY&charset=utf8mb4&connect_timeout=9")!;

        Assert.Equal(DatabaseKind.MySql, parsed.Kind);
        Assert.Equal("db.local:3307", parsed.DataSource);
        Assert.Equal("sales", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("p@ss;w", parsed.Password);
        Assert.Equal(["charset"], parsed.IgnoredOptions);
        var extras = new MySqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(MySqlSslMode.VerifyFull, extras.SslMode);
        Assert.Equal(9u, extras.ConnectionTimeout);
        Provider.BuildConnectionString(Profile(parsed.DataSource, parsed.ExtraOptions), null);
    }

    [Fact]
    public void Jdbc_properties()
    {
        var parsed = ConnectionStringParser.Parse(
            "jdbc:mysql://db.local/sales?user=app&password=x&useSSL=true&allowPublicKeyRetrieval=true&connectTimeout=5000&allowMultiQueries=true")!;

        Assert.Equal(DatabaseKind.MySql, parsed.Kind);
        Assert.Equal("db.local", parsed.DataSource);
        Assert.Equal("app", parsed.Username);
        Assert.Equal("x", parsed.Password);
        Assert.Equal(["allowMultiQueries"], parsed.IgnoredOptions);
        var extras = new MySqlConnectionStringBuilder(parsed.ExtraOptions);
        Assert.Equal(MySqlSslMode.Required, extras.SslMode);
        Assert.True(extras.AllowPublicKeyRetrieval);
        Assert.Equal(5u, extras.ConnectionTimeout);
    }

    [Theory]
    [InlineData("mariadb://db.local", "db.local", null)]
    [InlineData("jdbc:mariadb://db.local:3307/sales", "db.local:3307", "sales")]
    [InlineData("mysql://[::1]:3307/sales", "[::1]:3307", "sales")]
    [InlineData("Server=db.local;Port=3306;Database=sales;Uid=app;Pwd=x", "db.local:3306", "sales")]
    [InlineData("Host=db.local;Port=3306;Database=sales;User=app", "db.local:3306", "sales")]
    [InlineData("Server=db.local;Port=3310;Database=sales;User Id=app;SslMode=Required", "db.local:3310", "sales")]
    [InlineData("Server=db.local;Database=sales;Uid=app;Pwd=x;AllowPublicKeyRetrieval=True", "db.local", "sales")]
    [InlineData("server=db.local;database=sales;user=app;charset=utf8mb4", "db.local", "sales")]
    public void Other_forms(string text, string dataSource, string? database)
    {
        var parsed = ConnectionStringParser.Parse(text)!;

        Assert.Equal(DatabaseKind.MySql, parsed.Kind);
        Assert.Equal(dataSource, parsed.DataSource);
        Assert.Equal(database, parsed.Database);
    }

    [Fact]
    public void Options_the_provider_fixes_are_ignored_by_name()
    {
        var parsed = ConnectionStringParser.Parse("Server=db.local;Port=3306;AllowUserVariables=true;AllowLoadLocalInfile=true;Pooling=false")!;

        Assert.Equal(["allowloadlocalinfile", "allowuservariables"], parsed.IgnoredOptions.Select(o => o.ToLowerInvariant()).Order());
        Assert.False(new MySqlConnectionStringBuilder(parsed.ExtraOptions).Pooling);
    }

    [Theory]
    [InlineData("Server=db.local;Database=sales;Uid=app;Pwd=x", DatabaseKind.SqlServer)]
    [InlineData("Host=db.local;Port=5433;Database=sales;Username=app", DatabaseKind.PostgreSql)]
    [InlineData("Server=db.local;Port=5432;Database=sales;User Id=app", DatabaseKind.PostgreSql)]
    public void Strings_of_the_other_engines_keep_their_kind(string text, DatabaseKind kind) =>
        Assert.Equal(kind, ConnectionStringParser.Parse(text)!.Kind);
}
