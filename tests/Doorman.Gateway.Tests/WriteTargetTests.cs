namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.SqlAnalysis;

/// <summary>
/// The real analyzer's write targets through the gateway: blocked tables and allowed schemas see the table written
/// (also INSERT without INTO and UPDATE/DELETE TOP), and a grant is offered only when the one object is that table.
/// </summary>
public sealed class WriteTargetTests
{
    private static readonly SqlAnalyzer Analyzer = new();

    private static ConnectionProfile WritableProfile(ConnectionRules rules) =>
        GatewayFixture.NewProfile(
            permissions: GatewayFixture.Permissions(
                (SqlPermission.Insert, false), (SqlPermission.Update, false), (SqlPermission.Delete, false), (SqlPermission.Merge, false)),
            rules: rules);

    private static async Task<GatewayResult<ExecutionResult>> ExecuteAsync(
        GatewayFixture fx, string sql, DatabaseKind dialect = DatabaseKind.SqlServer)
    {
        fx.Analyzer.Register(sql, Analyzer.Analyze(sql, dialect));
        return await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);
    }

    [Theory]
    [InlineData("INSERT SECRET VALUES (1)")]
    [InlineData("INSERT SECRET SELECT * FROM OUTRA")]
    [InlineData("INSERT TOP (5) SECRET (A) SELECT A FROM OUTRA")]
    [InlineData("UPDATE TOP (5) SECRET SET A = 1 FROM OUTRA")]
    [InlineData("UPDATE TOP (5) SECRET SET A = 1")]
    [InlineData("DELETE TOP (5) SECRET FROM OUTRA")]
    [InlineData("DELETE s FROM SECRET s JOIN OUTRA o ON o.ID = s.ID")]
    [InlineData("MERGE TOP (5) SECRET USING OUTRA ON SECRET.ID = OUTRA.ID WHEN MATCHED THEN DELETE;")]
    public async Task Blocked_write_target_is_refused(string sql)
    {
        var fx = new GatewayFixture();
        fx.AddConnection(WritableProfile(new ConnectionRules { BlockedTables = ["SECRET"] }));

        var result = await ExecuteAsync(fx, sql);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Equal("SECRET", result.Detail);
        Assert.Empty(fx.Provider.Requests);
    }

    [Theory]
    [InlineData("IF 1 = 1 INSERT SECRET VALUES (1)", DatabaseKind.SqlServer)]
    [InlineData("WITH SECRET AS (SELECT * FROM OUTRA) DELETE FROM SECRET", DatabaseKind.PostgreSql)]
    [InlineData("DELETE x FROM OUTRA JOIN `secret` x ON 1", DatabaseKind.MySql)]
    [InlineData("INSERT INTO OUTRA WITH secret AS (SELECT * FROM secret) SELECT * FROM secret", DatabaseKind.MySql)]
    public async Task Blocked_write_target_in_a_batch_or_named_like_a_cte_is_refused(string sql, DatabaseKind dialect)
    {
        var fx = new GatewayFixture();
        var profile = WritableProfile(new ConnectionRules { BlockedTables = ["SECRET"] });
        fx.AddConnection(profile with { Permissions = profile.Permissions.With(SqlPermission.ProceduralCode, new PermissionRule(true, false)) });

        var result = await ExecuteAsync(fx, sql, dialect);

        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Write_target_outside_the_allowed_schemas_is_refused()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(WritableProfile(new ConnectionRules { AllowedSchemas = ["dbo"] }));

        var result = await ExecuteAsync(fx, "INSERT rh.FOLHA SELECT * FROM dbo.OUTRA");

        Assert.Equal(BlockReason.SchemaNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Fact]
    public async Task Write_without_a_clear_target_is_refused_before_the_database()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(WritableProfile(new ConnectionRules()));

        var result = await ExecuteAsync(fx, "UPDATE dbo.fn(1) SET A = 1");

        Assert.Equal(BlockReason.StatementNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    private static ApprovalRequest Request(string sql)
    {
        var analysis = Analyzer.Analyze(sql, DatabaseKind.SqlServer);
        Assert.True(analysis.IsValid, analysis.Error);
        return new ApprovalRequest
        {
            Client = GatewayFixture.NewClient(),
            ConnectionName = "VENDAS_DEV",
            Sql = sql,
            Operations = analysis.Statements.Select(statement => statement.Kind).Distinct().ToArray(),
            Permissions = analysis.RequiredPermissions.Order().ToArray(),
            Statements = analysis.Statements,
        };
    }

    [Theory]
    [InlineData("UPDATE x SET A = 1 FROM dbo.CLIENTES x", "dbo.CLIENTES")]
    [InlineData("DELETE c FROM dbo.CLIENTES c WHERE c.ID = 1", "dbo.CLIENTES")]
    [InlineData("WITH c AS (SELECT * FROM CLIENTES WHERE ID > 1) DELETE FROM c", "CLIENTES")]
    public void Grant_from_a_single_object_write_names_the_table_written(string sql, string table)
    {
        var scope = GrantScope.For(Request(sql));

        Assert.NotNull(scope);
        Assert.Equal([table], scope.Objects);
    }

    [Theory]
    [InlineData("UPDATE TOP (5) CLIENTES SET ATIVO = 0 FROM PEDIDOS")]
    [InlineData("UPDATE TOP (5) CLIENTES SET ATIVO = 0")]
    [InlineData("DELETE TOP (5) CLIENTES FROM PEDIDOS")]
    [InlineData("UPDATE x SET A = 1 WHERE EXISTS (SELECT 1 FROM PEDIDOS x WHERE x.ID = 1)")]
    [InlineData("UPDATE x SET A = 1 FROM (SELECT * FROM CLIENTES) x")]
    [InlineData("INSERT CLIENTES SELECT * FROM PEDIDOS")]
    [InlineData("MERGE TOP (5) CLIENTES USING PEDIDOS ON CLIENTES.ID = PEDIDOS.ID WHEN MATCHED THEN DELETE;")]
    public void Writes_whose_single_object_may_not_be_the_target_cannot_be_granted(string sql)
    {
        Assert.False(GrantScope.Supports(Request(sql)));
    }
}
