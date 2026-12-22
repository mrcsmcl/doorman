namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.SqlAnalysis;

/// <summary>
/// The real analyzer through the gateway: a blocked table is refused, a masked column stays masked and ordinary SQL still
/// runs when the FROM is a join in parentheses, a CTE with the name of a table, or another less common form.
/// </summary>
public sealed class HiddenTableTests
{
    private static readonly SqlAnalyzer Analyzer = new();

    private static async Task<(GatewayFixture Fixture, GatewayResult<ExecutionResult> Result)> ReadAsync(string sql, DatabaseKind dialect)
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(
            encryptedPassword: fx.Vault.Encrypt("secret"),
            rules: new ConnectionRules { BlockedTables = ["SECRET"], MaskedColumnPatterns = ["*CPF*"] }));
        fx.Analyzer.Register(sql, Analyzer.Analyze(sql, dialect));
        fx.Provider.Result = new ExecutionResult
        {
            Statements =
            [
                new StatementResult
                {
                    Index = 0,
                    Kind = StatementKind.Select,
                    Result = new QueryResult
                    {
                        Columns = [new ColumnInfo("ID", "INT"), new ColumnInfo("CPF", "VARCHAR")],
                        Rows = [[1, "12345678909"]],
                    },
                },
            ],
        };
        return (fx, await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default));
    }

    [Theory]
    [InlineData("SELECT * FROM (secret JOIN b ON 1=1)", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM (secret JOIN b ON 1=1)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (secret JOIN b ON 1=1)", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b JOIN (secret JOIN c ON 1=1) ON 1=1", DatabaseKind.SqlServer)]
    [InlineData("WITH a AS (SELECT * FROM secret), secret AS (SELECT 1 AS x) SELECT * FROM a", DatabaseKind.SqlServer)]
    [InlineData("WITH secret AS (SELECT * FROM secret) SELECT * FROM secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (WITH secret AS (SELECT 1 x FROM dual) SELECT * FROM secret) d, secret", DatabaseKind.Oracle)]
    [InlineData("SELECT * FROM b start, secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM vendas..secret", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM {oj secret LEFT OUTER JOIN b ON 1=1}", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM b /* /* */ ' */ JOIN secret ON 1=1 -- '", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM ONLY (secret)", DatabaseKind.PostgreSql)]
    public async Task Blocked_table_is_refused_however_the_from_is_written(string sql, DatabaseKind dialect)
    {
        var (fx, result) = await ReadAsync(sql, dialect);

        Assert.Equal(RequestOutcome.Blocked, result.Outcome);
        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(fx.Provider.Requests);
    }

    [Theory]
    [InlineData("SELECT * FROM (clientes c JOIN b ON 1=1)", DatabaseKind.SqlServer)]
    [InlineData("SELECT * FROM (clientes c JOIN b ON 1=1)", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (clientes c JOIN b ON 1=1)", DatabaseKind.Oracle)]
    [InlineData("WITH c AS (SELECT * FROM clientes) SELECT * FROM (c CROSS JOIN b)", DatabaseKind.SqlServer)]
    [InlineData("WITH secret AS (SELECT * FROM clientes) SELECT * FROM secret", DatabaseKind.PostgreSql)]
    [InlineData("SELECT * FROM (SELECT * FROM clientes) d", DatabaseKind.Oracle)]
    public async Task Allowed_tables_still_run_and_the_masked_column_stays_masked(string sql, DatabaseKind dialect)
    {
        var (fx, result) = await ReadAsync(sql, dialect);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Single(fx.Provider.Requests);
        var data = Assert.Single(result.Value!.Statements).Result!;
        Assert.Equal(["CPF"], data.MaskedColumns);
        Assert.Equal("***", data.Rows[0][1]);
    }
}
