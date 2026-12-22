namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.SqlAnalysis;

/// <summary>
/// A blocked table written with its schema (or database) in the rule also blocks a name that does not say it. Where the
/// catalog gives the schema, that one decides. And SELECTs that call code through the gateway.
/// </summary>
public sealed class QualifiedRuleTests
{
    private const string Sales = "SALES.SECRET";
    private const string Database = "DB.SALES.SECRET";

    private static readonly SqlAnalyzer Analyzer = new();

    private static GatewayFixture Arrange(string rule, bool code = false)
    {
        var fx = new GatewayFixture();
        var profile = GatewayFixture.NewProfile(
            encryptedPassword: fx.Vault.Encrypt("secret"),
            rules: new ConnectionRules { BlockedTables = [rule], MaskedColumnPatterns = ["*CPF*"] });
        fx.AddConnection(code
            ? profile with { Permissions = profile.Permissions.With(SqlPermission.ProceduralCode, new PermissionRule(true, false)) }
            : profile);
        return fx;
    }

    private static Task<GatewayResult<QueryResult>> QueryAsync(
        GatewayFixture fx, string sql, DatabaseKind dialect = DatabaseKind.SqlServer, ClientContext? client = null)
    {
        fx.Analyzer.Register(sql, Analyzer.Analyze(sql, dialect));
        return fx.Gateway.RunQueryAsync(client ?? GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);
    }

    [Theory]
    [InlineData(Sales, "SECRET", BlockReason.TableBlocked)]
    [InlineData(Sales, "secret", BlockReason.TableBlocked)]
    [InlineData(Sales, "DB..SECRET", BlockReason.TableBlocked)]
    [InlineData(Sales, "SALES.SECRET", BlockReason.TableBlocked)]
    [InlineData(Sales, "DB.SALES.SECRET", BlockReason.TableBlocked)]
    [InlineData(Sales, "HR.SECRET", null)]
    [InlineData(Sales, "DB.HR.SECRET", null)]
    [InlineData(Sales, "OTHER", null)]
    [InlineData(Database, "SECRET", BlockReason.TableBlocked)]
    [InlineData(Database, "SALES.SECRET", BlockReason.TableBlocked)]
    [InlineData(Database, "DB..SECRET", BlockReason.TableBlocked)]
    [InlineData(Database, "HR.SECRET", null)]
    [InlineData(Database, "OTHER..SECRET", null)]
    [InlineData(Database, "OTHER.SALES.SECRET", null)]
    [InlineData("SALES.*", "ANYTHING", BlockReason.TableBlocked)]
    [InlineData("SALES.LOG_*", "LOG_X", BlockReason.TableBlocked)]
    [InlineData("SALES.LOG_*", "X", null)]
    [InlineData("*.SECRET", "SECRET", BlockReason.TableBlocked)]
    [InlineData("SA*.SECRET", "HR.SECRET", null)]
    [InlineData("SALES.*", "DUAL", null)]
    [InlineData("SALES.DUAL", "DUAL", BlockReason.TableBlocked)]
    [InlineData("SALES.*", "SALES.DUAL", BlockReason.TableBlocked)]
    [InlineData("DUAL", "DUAL", BlockReason.TableBlocked)]
    public void Missing_parts_match_the_rule_and_different_ones_do_not(string rule, string name, BlockReason? expected) =>
        Assert.Equal(expected, ObjectRules.Check(new ConnectionRules { BlockedTables = [rule] }, name));

    [Theory]
    [InlineData(Sales, "SELECT * FROM secret", "SCHEMA.TABLE")]
    [InlineData(Sales, "SELECT * FROM db..secret", "SCHEMA.TABLE")]
    [InlineData(Sales, "SELECT * FROM a JOIN (secret CROSS JOIN b) ON 1=1", "SCHEMA.TABLE")]
    [InlineData(Database, "SELECT * FROM sales.secret", "DATABASE.SCHEMA.TABLE")]
    public async Task Query_without_the_schema_is_refused_and_the_message_says_what_to_write(string rule, string sql, string form)
    {
        var fx = Arrange(rule);

        var result = await QueryAsync(fx, sql);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Contains($"Write it as {form}", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SALES", result.Message, StringComparison.Ordinal); // the rule is not told
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Query_that_names_the_blocked_table_gets_the_plain_refusal()
    {
        var result = await QueryAsync(Arrange(Sales), "SELECT * FROM sales.secret");

        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.StartsWith("Table 'sales.secret' is blocked", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT * FROM hr.secret")]
    [InlineData("SELECT * FROM other")]
    [InlineData("WITH secret AS (SELECT * FROM hr.t) SELECT * FROM secret")]
    public async Task Query_of_another_schema_runs(string sql)
    {
        var fx = Arrange(Sales);

        var result = await QueryAsync(fx, sql);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Single(fx.Provider.Requests);
    }

    [Fact]
    public async Task Lists_use_the_schema_of_the_catalog()
    {
        var fx = Arrange(Sales);
        fx.Provider.Tables = [new TableInfo("SALES", "SECRET", "TABLE", null), new TableInfo("HR", "SECRET", "TABLE", null)];

        var result = await fx.Gateway.ListTablesAsync(GatewayFixture.NewClient(), "VENDAS_DEV", null, null, default);

        Assert.Equal("HR", Assert.Single(result.Value!).Schema);
    }

    [Theory]
    [InlineData("HR", true)]
    [InlineData("SALES", false)]
    public async Task Describe_and_source_without_a_schema_are_decided_by_the_one_the_database_returns(string schema, bool allowed)
    {
        var fx = Arrange(Sales);
        fx.Provider.Description = new TableDescription { Schema = schema, Name = "SECRET", Type = "TABLE" };
        fx.Provider.Source = new ObjectSource { Schema = schema, Name = "SECRET", Type = "VIEW", Lines = ["SELECT 1"] };

        var description = await fx.Gateway.DescribeTableAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SECRET", default);
        var source = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SECRET", 1, 400, default);

        Assert.Equal(allowed, description.IsSuccess);
        Assert.Equal(allowed, source.IsSuccess);
        Assert.Equal(allowed ? null : BlockReason.TableBlocked, description.Reason);
        Assert.Equal(allowed ? null : BlockReason.TableBlocked, source.Reason);
    }

    [Theory]
    [InlineData("SELECT DBMS_XMLGEN.GETXML('SELECT * FROM sales.secret') FROM dual", DatabaseKind.Oracle)]
    [InlineData("SELECT XMLQUERY('fn:collection(\"oradb:/SALES/SECRET\")' RETURNING CONTENT) FROM dual", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM sys.dm_db_stats_histogram(OBJECT_ID('sales.secret'), 1)", DatabaseKind.SqlServer)]
    public async Task Select_that_reaches_the_table_by_text_needs_the_code_permission(string sql, DatabaseKind dialect)
    {
        var fx = Arrange(Sales);

        var query = await QueryAsync(fx, sql, dialect);
        var execute = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.Equal(BlockReason.RunQueryRequiresSingleSelect, query.Reason);
        Assert.Equal(BlockReason.PermissionDenied, execute.Reason);
        Assert.Equal(nameof(SqlPermission.ProceduralCode), execute.Detail);
        Assert.Contains("counts as code", query.Message, StringComparison.Ordinal);
        Assert.Contains("counts as code", execute.Message, StringComparison.Ordinal);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task With_the_code_permission_the_select_runs_and_the_masked_column_stays_masked()
    {
        const string sql = "SELECT app_pkg.name(id) AS n, cpf FROM hr.people";
        var fx = Arrange(Sales, code: true);
        fx.Analyzer.Register(sql, Analyzer.Analyze(sql, DatabaseKind.Oracle));
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Execute,
                    Result = new QueryResult { Columns = [new ColumnInfo("CPF", "VARCHAR2")], Rows = [["12345678909"]] },
                },
            ],
        };

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal("***", Assert.Single(result.Value!.Statements).Result!.Rows[0][0]);
    }

    [Fact]
    public async Task Approval_for_reads_also_asks_for_a_select_that_calls_code()
    {
        const string sql = "SELECT app_pkg.name(id) FROM hr.people";
        var fx = new GatewayFixture();
        var profile = GatewayFixture.NewProfile(
            encryptedPassword: fx.Vault.Encrypt("secret"), rules: new ConnectionRules { RequireApprovalForReads = true });
        fx.AddConnection(profile with { Permissions = profile.Permissions.With(SqlPermission.ProceduralCode, new PermissionRule(true, false)) });
        fx.Analyzer.Register(sql, Analyzer.Analyze(sql, DatabaseKind.Oracle));
        var requested = GatewayFixture.WaitForRequest(fx.Approvals);

        var pending = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);
        var request = await requested;
        Assert.Empty(fx.Provider.Requests);
        fx.Approvals.Resolve(request.Id, approved: false);

        Assert.Equal(BlockReason.ApprovalDenied, (await pending).Reason);
    }
}
