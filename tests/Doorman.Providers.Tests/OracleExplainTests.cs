using Doorman.Core;

namespace Doorman.Providers.Tests;

public sealed class OracleExplainTests
{
    [Fact]
    public void StatementId_is_dmn_plus_24_upper_hex_and_unique()
    {
        var first = OracleProvider.NewStatementId();
        var second = OracleProvider.NewStatementId();

        Assert.Matches("^DMN[0-9A-F]{24}$", first);
        Assert.NotEqual(first, second);
        Assert.True(first.Length <= 30);
    }

    [Fact]
    public void ExplainText_puts_the_id_as_a_literal_and_keeps_the_statement()
    {
        var text = OracleProvider.BuildExplainText("DMN0123456789ABCDEF01234567", "SELECT * FROM CLIENTES WHERE ID = :1");

        Assert.Equal(
            "EXPLAIN PLAN SET STATEMENT_ID = 'DMN0123456789ABCDEF01234567' INTO PLAN_TABLE FOR SELECT * FROM CLIENTES WHERE ID = :1",
            text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("X'; DROP TABLE T; --")]
    [InlineData("dmn0123456789abcdef01234567")]
    [InlineData("DMN123")]
    public void ExplainText_rejects_ids_not_generated_by_doorman(string id) =>
        Assert.Throws<ArgumentException>(() => OracleProvider.BuildExplainText(id, "SELECT 1 FROM DUAL"));
}