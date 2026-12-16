using System.Collections;
using Doorman.Core;
using Npgsql;
using NpgsqlTypes;

namespace Doorman.Providers.Tests;

/// <summary>PostgreSQL provider pieces that need no server: connection string, parameters, queries, values.</summary>
public sealed class PostgreSqlProviderTests
{
    private static ConnectionProfile Profile(string? extra = null, string? database = "sales", string? user = "app") => new()
    {
        Name = "pg",
        Kind = DatabaseKind.PostgreSql,
        DataSource = "db-host:5433",
        Database = database,
        Username = user,
        ExtraOptions = extra ?? string.Empty,
    };

    // ---- connection string ----

    [Fact]
    public void ConnectionString_has_host_port_database_user_password_and_timeout()
    {
        var builder = new NpgsqlConnectionStringBuilder(new PostgreSqlProvider().BuildConnectionString(Profile(), "s3;cr=t'"));

        Assert.Equal("db-host:5433", builder.Host);
        Assert.Equal("sales", builder.Database);
        Assert.Equal("app", builder.Username);
        Assert.Equal("s3;cr=t'", builder.Password);
        Assert.Equal("Doorman", builder.ApplicationName);
        Assert.Equal(15, builder.Timeout);
        Assert.False(builder.NoResetOnClose);
        Assert.Equal(ArrayNullabilityMode.PerInstance, builder.ArrayNullabilityMode);
    }

    [Fact]
    public void ConnectionString_without_database_or_user_leaves_them_out()
    {
        var builder = new NpgsqlConnectionStringBuilder(
            new PostgreSqlProvider().BuildConnectionString(Profile(database: " ", user: null), null));

        Assert.Null(builder.Database);
        Assert.Null(builder.Username);
        Assert.Null(builder.Password);
    }

    [Theory]
    [InlineData("SSL Mode=Require", SslMode.Require)]
    [InlineData("sslmode=verifyfull", SslMode.VerifyFull)]
    [InlineData("SslMode=VerifyCA;Root Certificate=C:\\certs\\ca.pem", SslMode.VerifyCA)]
    public void Ssl_goes_in_the_extra_options(string extra, SslMode expected)
    {
        var builder = new NpgsqlConnectionStringBuilder(new PostgreSqlProvider().BuildConnectionString(Profile(extra), "x"));

        Assert.Equal(expected, builder.SslMode);
    }

    [Theory]
    [InlineData("Host=other", "has its own field")]
    [InlineData("Server=other", "has its own field")]
    [InlineData("Port=5432", "has its own field")]
    [InlineData("Password=x", "has its own field")]
    [InlineData("Username=x", "has its own field")]
    [InlineData("Database=x", "has its own field")]
    [InlineData("Passfile=C:\\pgpass.conf", "is not allowed")]
    [InlineData("SSL Password=x", "is not allowed")]
    [InlineData("No Reset On Close=true", "is not allowed")]
    [InlineData("Bogus=1", "not in the key=value")]
    public void Extra_options_cannot_replace_fields_keep_secrets_or_keep_session_state(string extra, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new PostgreSqlProvider().BuildConnectionString(Profile(extra), "x"));

        Assert.Contains(message, error.Message);
        Assert.DoesNotContain("C:\\pgpass", error.Message);
    }

    [Fact]
    public void Npgsql_sql_rewriting_is_turned_off()
    {
        _ = new PostgreSqlProvider();

        Assert.True(AppContext.TryGetSwitch("Npgsql.EnableSqlRewriting", out var enabled));
        Assert.False(enabled);
    }

    // ---- parameters ----

    [Fact]
    public void Named_parameters_become_positional_in_order_of_first_use()
    {
        const string Sql = "SELECT * FROM t WHERE a = @id AND b = @Name AND c = @ID AND d = @missing";
        using var connection = new NpgsqlConnection();
        using var command = DbCommands.Create(connection, Sql, 30);

        DbCommands.BindParameters(command, Sql, new Dictionary<string, object?>
        {
            ["NAME"] = "x'; DROP TABLE t; --",
            ["id"] = 42L,
            ["unused"] = "y",
            ["opt"] = null,
        });

        Assert.Equal("SELECT * FROM t WHERE a = $1 AND b = $2 AND c = $1 AND d = @missing", command.CommandText);
        var parameters = command.Parameters.Cast<NpgsqlParameter>().ToArray();
        Assert.Equal(2, parameters.Length);
        Assert.All(parameters, p => Assert.Equal(string.Empty, p.ParameterName));
        Assert.Equal(42L, parameters[0].Value);
        Assert.Equal("x'; DROP TABLE t; --", parameters[1].Value);
    }

    [Fact]
    public void Placeholders_inside_strings_comments_and_identifiers_are_left_alone()
    {
        const string Sql = "SELECT '@id', E'\\'@id', $$@id$$, $q$ @id $q$, \"@id\" -- @id\n/* @id /* @id */ */ FROM t WHERE x = @id AND y @> z";
        using var connection = new NpgsqlConnection();
        using var command = DbCommands.Create(connection, Sql, 30);

        DbCommands.BindParameters(command, Sql, new Dictionary<string, object?> { ["id"] = null });

        Assert.Equal(Sql.Replace("x = @id", "x = $1", StringComparison.Ordinal), command.CommandText);
        Assert.Equal(DBNull.Value, Assert.Single(command.Parameters.Cast<NpgsqlParameter>()).Value);
    }

    [Fact]
    public void Text_is_unchanged_when_no_parameter_is_used()
    {
        const string Sql = "SELECT @@ x, a@b FROM t";
        using var connection = new NpgsqlConnection();
        using var command = DbCommands.Create(connection, Sql, 30);

        DbCommands.BindParameters(command, Sql, new Dictionary<string, object?> { ["x"] = 1, ["b"] = 2 });

        Assert.Equal(Sql, command.CommandText);
        Assert.Empty(command.Parameters);
    }

    [Theory]
    [InlineData("SELECT @a, @b, @A FROM t", new[] { "a", "b" })]
    [InlineData("SELECT '@a' FROM t WHERE x = @b", new[] { "b" })]
    [InlineData("SELECT E'\\'@a' FROM t WHERE x = @b", new[] { "b" })]
    [InlineData("SELECT $$ @a $$, $1 FROM t WHERE x = @b", new[] { "b" })]
    [InlineData("SELECT 1 -- @a\r@b", new[] { "b" })]
    [InlineData("SELECT /* /* @a */ @b */ @c", new[] { "c" })]
    [InlineData("SELECT tsv @@ q, x @> y, @ -5 FROM t", new string[0])]
    public void The_scanner_reads_postgresql_text(string sql, string[] expected) =>
        Assert.Equal(expected, SqlParameterScanner.FindReferenced(sql, DatabaseKind.PostgreSql));

    // ---- names and queries ----

    [Theory]
    [InlineData("Customers", null, "customers")]
    [InlineData("Sales.Customers", "sales", "customers")]
    [InlineData("\"Sales\".\"Customers\"", "Sales", "Customers")]
    public void Table_names_fold_like_the_server(string input, string? schema, string name)
    {
        var parsed = TableNameParser.Parse(input, DatabaseKind.PostgreSql);

        Assert.Equal(schema, parsed.Schema);
        Assert.Equal(name, parsed.Name);
    }

    [Fact]
    public void Names_for_to_regclass_are_always_quoted()
    {
        Assert.Equal("\"my\"\"table\"", PostgreSqlNames.QuoteQualified(null, "my\"table"));
        Assert.Equal("\"s\".\"t\"", PostgreSqlNames.QuoteQualified("s", "t"));
        Assert.Equal("abc\u00C9", PostgreSqlNames.Fold("ABC\u00C9"));
    }

    [Fact]
    public void Metadata_filters_are_bound_never_concatenated()
    {
        var (tables, tableParameters) = PostgreSqlProvider.BuildListTablesQuery("evil'; --", "x'%", 50);
        Assert.DoesNotContain("evil", tables);
        Assert.Contains("n.nspname = $2", tables);
        Assert.EndsWith("LIMIT $3", tables);
        Assert.Equal(["x'%", "evil'; --", (object)50], tableParameters.Select(p => p.Value));
        Assert.All(tableParameters, p => Assert.Equal(string.Empty, p.Name));

        var (allTables, allParameters) = PostgreSqlProvider.BuildListTablesQuery(null, null, 10);
        Assert.Contains("information_schema", allTables);
        Assert.Equal(["%", (object)10], allParameters.Select(p => p.Value));

        var (allColumns, _) = PostgreSqlProvider.BuildFindColumnsQuery("%cpf%", null, 5);
        Assert.Contains("information_schema", allColumns);
        Assert.Contains("pg_catalog'", allColumns);

        var (columns, columnParameters) = PostgreSqlProvider.BuildFindColumnsQuery("%cpf%", "evil'", 5);
        Assert.DoesNotContain("evil", columns);
        Assert.Contains("ILIKE $1", columns);
        Assert.Equal(["%cpf%", "evil'", (object)5], columnParameters.Select(p => p.Value));

        var (source, sourceParameters) = PostgreSqlProvider.BuildSourceQuery(null, "f");
        Assert.Contains("path_order IS NOT NULL", source);
        Assert.Equal(["f"], sourceParameters.Select(p => p.Value));
        Assert.Equal(["f", "s"], PostgreSqlProvider.BuildSourceQuery("s", "f").Parameters.Select(p => p.Value));

        Assert.Throws<ArgumentOutOfRangeException>(() => PostgreSqlProvider.BuildListTablesQuery(null, null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PostgreSqlProvider.BuildFindColumnsQuery("%", null, 0));
    }

    [Theory]
    [InlineData("r", "TABLE")]
    [InlineData("p", "TABLE")]
    [InlineData("f", "TABLE")]
    [InlineData("v", "VIEW")]
    [InlineData("m", "VIEW")]
    public void Relation_kinds_map_to_table_or_view(string relkind, string expected) =>
        Assert.Equal(expected, PostgreSqlProvider.RelationType(relkind));

    // ---- plan and estimate ----

    [Theory]
    [InlineData("[{\"Plan\": {\"Node Type\": \"Seq Scan\", \"Plan Rows\": 1234}}]", 1234L)]
    [InlineData("[{\"Plan\": {\"Node Type\": \"ModifyTable\", \"Plan Rows\": 0, \"Plans\": [{\"Plan Rows\": 77}]}}]", 77L)]
    [InlineData("[{\"Plan\": {\"Plan Rows\": 2.5e6}}]", 2500000L)]
    [InlineData("[{\"Plan\": {}}]", null)]
    [InlineData("[]", null)]
    [InlineData("not json", null)]
    public void Estimate_reads_plan_rows(string json, long? expected) =>
        Assert.Equal(expected, PostgreSqlProvider.ParsePlanRows(json));

    [Fact]
    public async Task Estimate_is_null_for_statements_that_have_no_plan_without_connecting()
    {
        var statement = new SqlStatement { Text = "CREATE TABLE t (a int)", Kind = StatementKind.Ddl };

        Assert.Null(await new PostgreSqlProvider().EstimateRowsAsync(Profile(), "x", statement, 5, CancellationToken.None));
    }

    [Fact]
    public async Task Bad_requests_are_refused_before_connecting()
    {
        var provider = new PostgreSqlProvider();
        var statement = new SqlStatement { Text = "SELECT 1", Kind = StatementKind.Select };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => provider.ExplainAsync(Profile(), "x", statement, -1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.ExecuteAsync(
            Profile(),
            "x",
            new ExecutionRequest { Statements = [statement], SampleRows = ExecutionRunner.MaxSampleRows + 1 },
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.ExecuteWithConfirmationAsync(
            Profile(),
            "x",
            new ExecutionRequest { Statements = [statement] },
            (_, _) => Task.FromResult(true),
            CancellationToken.None));
    }

    // ---- values ----

    [Fact]
    public void Values_npgsql_returns_become_plain_types()
    {
        Assert.Equal("{1,2,NULL}", PostgreSqlValues.Normalize(new int?[] { 1, 2, null }));
        Assert.Equal("{a,\"b c\",\"\",\"x,y\"}", PostgreSqlValues.Normalize(new[] { "a", "b c", "", "x,y" }));
        Assert.Equal("{{1,2},{3,4}}", PostgreSqlValues.Normalize(new[,] { { 1, 2 }, { 3, 4 } }));
        Assert.Equal("101", PostgreSqlValues.Normalize(new BitArray([true, false, true])));
        Assert.Equal("\"k\"=>\"v\", \"n\"=>NULL", PostgreSqlValues.Normalize(new Dictionary<string, string?> { ["k"] = "v", ["n"] = null }));
        Assert.Equal("1 mon 2 days 03:04:05.5", PostgreSqlValues.Normalize(new NpgsqlInterval(1, 2, 11_045_500_000)));
        Assert.Equal("-30:00:00", PostgreSqlValues.Normalize(new NpgsqlInterval(0, 0, -108_000_000_000)));
        Assert.Equal("<binary 3 bytes>", PostgreSqlValues.Normalize(new byte[] { 1, 2, 3 }));
        Assert.Equal(5L, PostgreSqlValues.Normalize(5));
        Assert.Null(PostgreSqlValues.Normalize(DBNull.Value));
    }
}
