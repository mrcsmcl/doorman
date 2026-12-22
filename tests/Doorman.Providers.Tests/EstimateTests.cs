using Doorman.Providers;

namespace Doorman.Providers.Tests;

public sealed class EstimateTests
{
    private static string Plan(string attributes) =>
        """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5"><BatchSequence><Batch><Statements>"""
        + $"""<StmtSimple StatementText="SELECT &#x1;" {attributes}><QueryPlan><RelOp EstimateRows="9" /></QueryPlan></StmtSimple>"""
        + """<StmtSimple StatementType="SELECT" StatementEstRows="77" /></Statements></Batch></BatchSequence></ShowPlanXML>""";

    [Theory]
    [InlineData("StatementType=\"SELECT\" StatementEstRows=\"5000\"", 5000L)]
    [InlineData("StatementType=\"SELECT\" StatementEstRows=\"156.926\"", 157L)]
    [InlineData("StatementType=\"SELECT\" StatementEstRows=\"1.5E+006\"", 1_500_000L)]
    [InlineData("StatementType=\"SELECT\" StatementEstRows=\"1e+300\"", long.MaxValue)]
    [InlineData("StatementType=\"SELECT WITHOUT QUERY\"", 1L)]
    [InlineData("StatementType=\"SELECT\"", null)]
    [InlineData("StatementType=\"SELECT\" StatementEstRows=\"x\"", null)]
    public void SqlServer_reads_the_estimate_of_the_first_statement(string attributes, long? expected) =>
        Assert.Equal(expected, SqlServerProvider.ParseEstimatedRows(Plan(attributes)));

    [Theory]
    [InlineData("")]
    [InlineData("<ShowPlanXML>")]
    [InlineData("<ShowPlanXML />")]
    public void SqlServer_has_no_estimate_in_an_unreadable_plan(string xml) =>
        Assert.Null(SqlServerProvider.ParseEstimatedRows(xml));

    [Fact]
    public void Oracle_reads_row_zero_of_its_own_plan_by_a_bound_id()
    {
        Assert.Contains("FROM PLAN_TABLE WHERE statement_id = :id AND id = 0", OracleProvider.PlanRowsText);
        Assert.Contains("LEAST(cardinality, 9223372036854775807)", OracleProvider.PlanRowsText);
    }
}
