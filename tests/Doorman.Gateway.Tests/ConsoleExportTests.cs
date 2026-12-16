namespace Doorman.Gateway.Tests;

using System.Globalization;
using System.Text.Json;
using Doorman.Core;

/// <summary>What the Console grid shows, copies and exports (CSV and JSON) from a result set.</summary>
public sealed class ConsoleExportTests
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static readonly QueryResult Sample = new()
    {
        Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2"), new ColumnInfo("VALOR", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2")],
        Rows =
        [
            [1L, "Ana; \"A\"", 10.5m, null],
            [2L, "linha 1\r\nlinha 2", null, " x"],
        ],
    };

    [Fact]
    public void Values_are_shown_in_pt_BR()
    {
        Assert.Null(ConsoleExport.Display(null, PtBr));
        Assert.Equal("1234,5", ConsoleExport.Display(1234.5m, PtBr));
        Assert.Equal("12345678901234", ConsoleExport.Display(12345678901234L, PtBr));
        Assert.Equal("0,1", ConsoleExport.Display(0.1d, PtBr));
        Assert.Equal("31/12/2026 23:59:58", ConsoleExport.Display(new DateTime(2026, 12, 31, 23, 59, 58), PtBr));
        Assert.Equal("31/12/2026 23:59:58.5", ConsoleExport.Display(new DateTime(2026, 12, 31, 23, 59, 58, 500), PtBr));
        Assert.Equal("1.02:03:04", ConsoleExport.Display(new TimeSpan(1, 2, 3, 4), PtBr));
        Assert.Equal("true", ConsoleExport.Display(true, PtBr));
    }

    [Fact]
    public void Csv_uses_semicolons_and_quotes_what_needs_it()
    {
        var csv = ConsoleExport.ToCsv(Sample, PtBr);

        Assert.Equal(
            "ID;NOME;VALOR;NOME\r\n" +
            "1;\"Ana; \"\"A\"\"\";10,5;\r\n" +
            "2;\"linha 1\r\nlinha 2\";;\" x\"\r\n",
            csv);
    }

    [Fact]
    public void Json_keeps_types_and_renames_repeated_columns()
    {
        var json = ConsoleExport.ToJson(Sample);

        using var document = JsonDocument.Parse(json);
        var first = document.RootElement[0];
        Assert.Equal(1, first.GetProperty("ID").GetInt64());
        Assert.Equal("Ana; \"A\"", first.GetProperty("NOME").GetString());
        Assert.Equal(10.5m, first.GetProperty("VALOR").GetDecimal());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("NOME_2").ValueKind);
        Assert.Equal(2, document.RootElement.GetArrayLength());
        Assert.Contains("linha 1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_writes_dates_in_ISO_8601()
    {
        var result = new QueryResult
        {
            Columns = [new ColumnInfo("D", "DATE"), new ColumnInfo("O", "TIMESTAMPTZ")],
            Rows = [[new DateTime(2026, 1, 2, 3, 4, 5), new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-3))]],
        };

        using var document = JsonDocument.Parse(ConsoleExport.ToJson(result));

        Assert.Equal("2026-01-02T03:04:05", document.RootElement[0].GetProperty("D").GetString());
        Assert.Equal("2026-01-02T03:04:05-03:00", document.RootElement[0].GetProperty("O").GetString());
    }

    [Fact]
    public void Text_copy_is_tab_separated_with_a_header_and_flat_values()
    {
        Assert.Equal(
            "ID\tNOME\tVALOR\tNOME\r\n2\tlinha 1 linha 2\t\t x\r\n",
            ConsoleExport.ToText(Sample, 1, 1, PtBr));
        Assert.Equal(3, ConsoleExport.ToText(Sample, 0, 99, PtBr).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("A\r\n", ConsoleExport.ToText(new QueryResult { Columns = [new ColumnInfo("A", "X")] }, 0, 0, PtBr));
    }
}
