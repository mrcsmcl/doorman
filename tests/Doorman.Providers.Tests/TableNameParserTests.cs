using Doorman.Core;

namespace Doorman.Providers.Tests;

public sealed class TableNameParserTests
{
    [Fact]
    public void Oracle_UnqualifiedLowerCase_IsUpperCased()
    {
        var name = TableNameParser.Parse("a", DatabaseKind.Oracle);

        Assert.Null(name.Schema);
        Assert.Equal("A", name.Name);
    }

    [Fact]
    public void Oracle_SchemaAndTable_AreUpperCased()
    {
        var name = TableNameParser.Parse("s.a", DatabaseKind.Oracle);

        Assert.Equal("S", name.Schema);
        Assert.Equal("A", name.Name);
    }

    [Fact]
    public void Oracle_QuotedName_KeepsItsCase()
    {
        var name = TableNameParser.Parse("\"Mixed\"", DatabaseKind.Oracle);

        Assert.Null(name.Schema);
        Assert.Equal("Mixed", name.Name);
    }

    [Fact]
    public void Oracle_QuotedDoubleQuoteInsideName_IsUnescaped()
    {
        var name = TableNameParser.Parse("\"A\"\"B\"", DatabaseKind.Oracle);

        Assert.Equal("A\"B", name.Name);
    }

    [Fact]
    public void Oracle_SchemaQuotedTableUnquoted_MixesRules()
    {
        var name = TableNameParser.Parse("\"app\".orders", DatabaseKind.Oracle);

        Assert.Equal("app", name.Schema);
        Assert.Equal("ORDERS", name.Name);
    }

    [Fact]
    public void SqlServer_Brackets_AreRemoved_AndSpacesKept()
    {
        var name = TableNameParser.Parse("[dbo].[My Table]", DatabaseKind.SqlServer);

        Assert.Equal("dbo", name.Schema);
        Assert.Equal("My Table", name.Name);
    }

    [Fact]
    public void SqlServer_UnquotedName_KeepsItsCase()
    {
        var name = TableNameParser.Parse("dbo.Pessoa", DatabaseKind.SqlServer);

        Assert.Equal("dbo", name.Schema);
        Assert.Equal("Pessoa", name.Name);
    }

    [Fact]
    public void SqlServer_BracketEscapes_AreUnescaped()
    {
        var name = TableNameParser.Parse("[a]]b]", DatabaseKind.SqlServer);

        Assert.Equal("a]b", name.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a.")]
    [InlineData(".a")]
    [InlineData("a.b.c")]
    [InlineData("a b\"c")]
    [InlineData("\"unclosed")]
    [InlineData("\"\"")]
    [InlineData("[a]b")]
    public void InvalidNames_AreRejectedWithoutEchoingTheInput(string input)
    {
        var error = Assert.Throws<ArgumentException>(() => TableNameParser.Parse(input, DatabaseKind.Oracle));

        Assert.StartsWith("The table must be written as TABLE or SCHEMA.TABLE.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NullInput_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => TableNameParser.Parse(null!, DatabaseKind.Oracle));
    }
}
