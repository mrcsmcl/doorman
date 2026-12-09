using System.Diagnostics;
using System.Text;

using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

public sealed class RobustnessAnalyzerTests
{
    [Fact]
    public void Crlf_line_endings_split_go_batches_and_slash_blocks()
    {
        var sqlServer = SqlTestHelper.SqlServer("SELECT 1\r\nGO\r\nSELECT 2\r\n");
        Assert.Equal(new[] { StatementKind.Select, StatementKind.Select }, SqlTestHelper.Kinds(sqlServer));

        var oracle = SqlTestHelper.Oracle("DECLARE v NUMBER;\r\nBEGIN NULL; END;\r\n/\r\nSELECT 1 FROM DUAL\r\n");
        Assert.Equal(new[] { StatementKind.ProceduralBlock, StatementKind.Select }, SqlTestHelper.Kinds(oracle));
    }

    [Fact]
    public void Tabs_and_mixed_case_keywords_are_recognized()
    {
        var r = SqlTestHelper.Oracle("\tSeLeCt\t*\tFrOm\tA\tWhErE\tX\t=\t1\tfOr\tUpDaTe");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
        Assert.True(r.Statements[0].HasRowLocking);
    }

    [Fact]
    public void Go_with_trailing_text_is_not_a_batch_separator()
    {
        var r = SqlTestHelper.SqlServer("SELECT 1\nGO 2\nSELECT 2");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
    }

    [Fact]
    public void Very_long_input_is_analyzed_quickly()
    {
        var builder = new StringBuilder(110_000);
        while (builder.Length < 100_000)
        {
            builder.Append("SELECT a.x, b.y FROM SCHEMA1.TABELA_GRANDE a JOIN OUTRA b ON b.id = a.id WHERE a.n LIKE '%x;y%' -- c\n;\n");
        }

        var watch = Stopwatch.StartNew();
        var r = SqlTestHelper.Oracle(builder.ToString());
        watch.Stop();

        Assert.True(r.IsValid, r.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Took {watch.Elapsed}.");
    }

    [Theory]
    [InlineData("'")]
    [InlineData("\"")]
    [InlineData("[")]
    [InlineData("q'[")]
    [InlineData("(")]
    [InlineData(")")]
    [InlineData("/*")]
    [InlineData("@")]
    [InlineData("\0")]
    [InlineData("q'")]
    [InlineData("N'")]
    public void Malformed_input_never_throws(string sql)
    {
        var oracle = SqlTestHelper.Oracle(sql);
        var sqlServer = SqlTestHelper.SqlServer(sql);
        Assert.NotNull(oracle);
        Assert.NotNull(sqlServer);
    }

    [Fact]
    public void Null_input_is_refused_instead_of_thrown()
    {
        var r = SqlTestHelper.Oracle(null!);
        Assert.False(r.IsValid);
        Assert.Equal(BlockReason.ParseError, r.ErrorReason);
    }

    [Fact]
    public void Semicolon_inside_parentheses_does_not_split()
    {
        var r = SqlTestHelper.SqlServer("SELECT (SELECT 1; ) FROM A");
        SqlTestHelper.AssertSingle(r, StatementKind.Select);
    }
}
