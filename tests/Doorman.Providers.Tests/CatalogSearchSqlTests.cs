namespace Doorman.Providers.Tests;

public sealed class CatalogSearchSqlTests
{
    [Fact]
    public void Oracle_find_columns_binds_pattern_schema_and_limit()
    {
        var (sql, parameters) = OracleProvider.BuildFindColumnsQuery("%cpf%", "sales", 1000);

        Assert.Contains("FROM all_tab_columns", sql);
        Assert.Contains("c.column_name LIKE :pattern", sql);
        Assert.Contains("c.owner = :owner", sql);
        Assert.EndsWith("FETCH FIRST :max_results ROWS ONLY", sql);
        Assert.DoesNotContain("CPF", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            new (string, object?)[] { ("pattern", "%CPF%"), ("owner", "SALES"), ("max_results", 1000) },
            parameters.ToArray());
    }

    [Fact]
    public void Oracle_find_columns_without_schema_searches_every_visible_owner()
    {
        var (sql, parameters) = OracleProvider.BuildFindColumnsQuery("%CPF%", null, 10);

        Assert.DoesNotContain(":owner", sql);
        Assert.Equal(2, parameters.Count);
    }

    [Theory]
    [InlineData("VARCHAR2", 50, 200, null, null, "VARCHAR2(50)")]
    [InlineData("NUMBER", null, 22, 10, 2, "NUMBER(10,2)")]
    [InlineData("NUMBER", null, 22, 10, 0, "NUMBER(10)")]
    [InlineData("NUMBER", null, 22, null, null, "NUMBER")]
    [InlineData("RAW", 0, 16, null, null, "RAW(16)")]
    [InlineData("DATE", 0, 7, null, null, "DATE")]
    public void Oracle_column_types_are_formatted(
        string type, int? charLength, int? dataLength, int? precision, int? scale, string expected) =>
        Assert.Equal(expected, OracleProvider.FormatColumnType(type, charLength, dataLength, precision, scale));

    [Fact]
    public void Oracle_wrapped_source_is_detected_from_the_header_line()
    {
        Assert.True(OracleProvider.IsWrapped(["PROCEDURE P_X wrapped ", "a000000"]));
        Assert.False(OracleProvider.IsWrapped(["PROCEDURE P_X IS", "BEGIN NULL; END;"]));
        Assert.False(OracleProvider.IsWrapped([]));
    }

    [Fact]
    public void Oracle_stored_text_is_split_without_terminators()
    {
        Assert.Equal(new[] { "a", "", "b" }, OracleProvider.SplitText("a\n\nb\n"));
        Assert.Equal(new[] { "" }, OracleProvider.SplitText("\n"));
        Assert.Equal(new[] { "a", "b" }, OracleProvider.SplitText("a\r\nb"));
    }

    [Fact]
    public void SqlServer_find_columns_binds_pattern_schema_and_limit()
    {
        var (sql, parameters) = SqlServerProvider.BuildFindColumnsQuery("%cpf%", "dbo", 1000);

        Assert.Contains("c.name LIKE @pattern", sql);
        Assert.Contains("s.name = @schema", sql);
        Assert.StartsWith("SELECT TOP (@max_results)", sql.TrimStart());
        Assert.DoesNotContain("cpf", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            new (string, object?)[] { ("@max_results", 1000), ("@pattern", "%cpf%"), ("@schema", "dbo") },
            parameters.ToArray());
    }

    [Theory]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varchar", 20, 0, 0, "varchar(20)")]
    [InlineData("decimal", 9, 10, 2, "decimal(10,2)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void SqlServer_column_types_are_formatted(string type, int maxLength, int precision, int scale, string expected) =>
        Assert.Equal(expected, SqlServerProvider.FormatColumnType(type, maxLength, precision, scale));

    [Fact]
    public void SqlServer_definitions_are_split_into_lines() =>
        Assert.Equal(new[] { "a", "b", "c" }, SqlServerProvider.SplitDefinition("a\r\nb\nc"));
}