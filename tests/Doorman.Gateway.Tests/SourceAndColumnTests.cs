namespace Doorman.Gateway.Tests;

using Doorman.Core;

/// <summary>find_columns and get_source.</summary>
public sealed class SourceAndColumnTests
{
    private static ObjectSource Source(string schema, string name, int lines) => new()
    {
        Schema = schema,
        Name = name,
        Type = "PROCEDURE",
        Lines = Enumerable.Range(1, lines).Select(i => $"line {i}").ToArray(),
    };

    [Fact]
    public async Task Find_columns_filters_disallowed_schemas_and_blocked_tables()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"], BlockedTables = ["LOG_*"] });
        fx.Provider.Columns =
        [
            new ColumnMatch("SALES", "CLIENTES", "CPF", "VARCHAR2(11)"),
            new ColumnMatch("HR", "FOLHA", "CPF", "VARCHAR2(11)"),
            new ColumnMatch("SALES", "LOG_ACESSO", "CPF", "VARCHAR2(11)"),
        ];

        var result = await fx.Gateway.FindColumnsAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "%CPF%", null, default);

        Assert.Equal("CLIENTES", Assert.Single(result.Value!).Table);
        Assert.Equal("find_columns", Assert.Single(fx.History.Entries).Tool);
        Assert.Equal(1, fx.History.Entries[0].RowCount);
    }

    [Theory]
    [InlineData("%")]
    [InlineData("%%")]
    [InlineData("%ab%")]
    [InlineData("a_")]
    [InlineData("")]
    public async Task Find_columns_refuses_short_patterns_before_the_provider(string pattern)
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();

        var result = await fx.Gateway.FindColumnsAsync(GatewayFixture.NewClient(), "VENDAS_DEV", pattern, null, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(BlockReason.ParseError, result.Reason);
        Assert.Empty(fx.Provider.FindColumnsCalls);
        Assert.Equal("find_columns", Assert.Single(fx.History.Entries).Tool);
    }

    [Fact]
    public async Task Find_columns_returns_at_most_200_and_passes_schema_and_pattern()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Provider.Columns = Enumerable.Range(0, 500)
            .Select(i => new ColumnMatch("SALES", $"T{i}", "CPF", "NUMBER"))
            .ToArray();

        var result = await fx.Gateway.FindColumnsAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "%CPF%", "SALES", default);

        Assert.Equal(200, result.Value!.Count);
        var call = Assert.Single(fx.Provider.FindColumnsCalls);
        Assert.Equal("%CPF%", call.Pattern);
        Assert.Equal("SALES", call.Schema);
        Assert.True(call.Limit > 200);
    }

    [Fact]
    public async Task Find_columns_is_blocked_when_paused()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Control.Pause();

        var result = await fx.Gateway.FindColumnsAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "%CPF%", null, default);

        Assert.Equal(BlockReason.Paused, result.Reason);
        Assert.Empty(fx.Provider.FindColumnsCalls);
    }

    [Fact]
    public async Task Get_source_of_a_blocked_table_is_refused_before_the_provider()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { BlockedTables = ["SALES.SECRET"] });

        var result = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.SECRET", 1, 400, default);

        Assert.Equal(BlockReason.TableBlocked, result.Reason);
        Assert.Empty(fx.Provider.GetSourceCalls);
    }

    [Fact]
    public async Task Get_source_in_a_disallowed_schema_is_refused()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"] });

        var result = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "HR.P_FOLHA", 1, 400, default);

        Assert.Equal(BlockReason.SchemaNotAllowed, result.Reason);
        Assert.Empty(fx.Provider.GetSourceCalls);
    }

    [Fact]
    public async Task Get_source_of_an_unqualified_name_is_checked_against_the_returned_schema()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection(rules: new ConnectionRules { AllowedSchemas = ["SALES"] });
        fx.Provider.Source = Source("HR", "P_FOLHA", 3);

        var result = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "P_FOLHA", 1, 400, default);

        Assert.Equal(BlockReason.SchemaNotAllowed, result.Reason);
        Assert.Equal("HR.P_FOLHA", result.Detail);
    }

    [Fact]
    public async Task Get_source_slices_lines_and_reports_the_total()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Provider.Source = Source("SALES", "P_X", 1000);

        var first = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.P_X", 1, 5000, default);
        var second = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.P_X", 401, 10, default);
        var beyond = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.P_X", 2000, 10, default);

        Assert.Equal(400, first.Value!.Lines.Count);
        Assert.Equal(1000, first.Value.TotalLines);
        Assert.Equal("line 1", first.Value.Lines[0]);
        Assert.Equal(401, second.Value!.StartLine);
        Assert.Equal(new[] { "line 401", "line 402", "line 403", "line 404", "line 405", "line 406", "line 407", "line 408", "line 409", "line 410" }, second.Value.Lines);
        Assert.Empty(beyond.Value!.Lines);
        Assert.Equal(1000, beyond.Value.TotalLines);
        Assert.Equal("get_source", fx.History.Entries[0].Tool);
        Assert.Equal(400, fx.History.Entries[0].RowCount);
    }

    [Fact]
    public async Task Get_source_not_found_is_a_failure()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();

        var result = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "P_NADA", 1, 400, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.Equal("get_source", Assert.Single(fx.History.Entries).Tool);
    }

    [Fact]
    public async Task Get_source_keeps_the_encrypted_flag()
    {
        var fx = new GatewayFixture();
        fx.AddReadOnlyConnection();
        fx.Provider.Source = new ObjectSource { Schema = "SALES", Name = "P_X", Type = "PROCEDURE", IsEncrypted = true };

        var result = await fx.Gateway.GetSourceAsync(GatewayFixture.NewClient(), "VENDAS_DEV", "SALES.P_X", 1, 400, default);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.IsEncrypted);
        Assert.Empty(result.Value.Lines);
    }
}