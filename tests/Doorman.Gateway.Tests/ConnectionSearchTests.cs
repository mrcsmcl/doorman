namespace Doorman.Gateway.Tests;

using Doorman.Core;

/// <summary>Search and filters of the Conexões screen (ConnectionSearch in Doorman.Core).</summary>
public sealed class ConnectionSearchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    private static readonly ConnectionProfile SalesDev = new()
    {
        Name = "VENDAS_DEV",
        Description = "Banco de vendas (desenvolvimento)",
        Kind = DatabaseKind.Oracle,
        Environment = EnvironmentKind.Development,
        DataSource = "db-dev.local:1521/VENDAS",
        IsEnabled = true,
    };

    private static readonly ConnectionProfile StockStaging = new()
    {
        Name = "ESTOQUE_HML",
        Description = "Estoque (homologação)",
        Kind = DatabaseKind.SqlServer,
        Environment = EnvironmentKind.Staging,
        DataSource = "sqlhost-hml,1433",
        Database = "CATALOGO",
    };

    private static readonly ConnectionProfile SalesProd = new()
    {
        Name = "VENDAS_PROD",
        Description = "Produção — só leitura",
        Kind = DatabaseKind.Oracle,
        Environment = EnvironmentKind.Production,
        DataSource = "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db-prod.local)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=VENDASPRD)))",
        TnsAlias = "VENDAS_ALIAS",
        IsEnabled = true,
        EnabledUntil = Now.AddHours(-1),
    };

    private static readonly ConnectionProfile[] All = [SalesDev, StockStaging, SalesProd];

    private static string[] Names(ConnectionFilter filter) =>
        ConnectionSearch.Filter(All, filter, Now).Select(profile => profile.Name).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_query_and_no_filters_return_everything_in_order(string query)
    {
        var filter = new ConnectionFilter { Query = query };

        Assert.True(filter.IsEmpty);
        Assert.Equal(["VENDAS_DEV", "ESTOQUE_HML", "VENDAS_PROD"], Names(filter));
    }

    [Theory]
    [InlineData("vendas_dev")]
    [InlineData("Vendas_Dev")]
    [InlineData("VENDAS_DEV")]
    public void Name_matches_ignoring_case(string query)
    {
        Assert.Equal(["VENDAS_DEV"], Names(new ConnectionFilter { Query = query }));
    }

    [Theory]
    [InlineData("producao")]
    [InlineData("PRODUCAO")]
    [InlineData("Produção")]
    [InlineData("PRODUÇÃO")]
    public void Description_matches_ignoring_accents_and_case(string query)
    {
        Assert.Equal(["VENDAS_PROD"], Names(new ConnectionFilter { Query = query }));
    }

    [Fact]
    public void Accented_query_matches_text_without_accents()
    {
        var plain = SalesDev with { Description = "Homologacao de vendas" };

        Assert.True(ConnectionSearch.Matches(plain, new ConnectionFilter { Query = "homologação" }, Now));
        Assert.True(ConnectionSearch.Matches(StockStaging, new ConnectionFilter { Query = "HOMOLOGACAO" }, Now));
    }

    [Theory]
    [InlineData("db-dev.local", "VENDAS_DEV")]
    [InlineData("1521/vendas", "VENDAS_DEV")]
    [InlineData("sqlhost-hml", "ESTOQUE_HML")]
    [InlineData("catalogo", "ESTOQUE_HML")]
    [InlineData("vendas_alias", "VENDAS_PROD")]
    [InlineData("db-prod.local", "VENDAS_PROD")]
    [InlineData("vendasprd", "VENDAS_PROD")]
    public void Address_fields_are_searched(string query, string expected)
    {
        Assert.Equal([expected], Names(new ConnectionFilter { Query = query }));
    }

    [Fact]
    public void Every_word_must_match_but_each_may_be_in_a_different_field()
    {
        Assert.Equal(["VENDAS_PROD"], Names(new ConnectionFilter { Query = "vendas leitura" }));
        Assert.Equal(["VENDAS_DEV", "VENDAS_PROD"], Names(new ConnectionFilter { Query = "vendas" }));
        Assert.Empty(Names(new ConnectionFilter { Query = "vendas estoque" }));
    }

    [Fact]
    public void Text_that_is_nowhere_matches_nothing()
    {
        Assert.Empty(Names(new ConnectionFilter { Query = "clientes" }));
    }

    [Fact]
    public void Fields_the_search_does_not_cover_are_ignored()
    {
        var profile = SalesDev with { Username = "LEITOR", AiInstructions = "pedidos" };

        Assert.False(ConnectionSearch.Matches(profile, new ConnectionFilter { Query = "leitor" }, Now));
        Assert.False(ConnectionSearch.Matches(profile, new ConnectionFilter { Query = "pedidos" }, Now));
    }

    [Fact]
    public void Environment_filter()
    {
        Assert.Equal(["ESTOQUE_HML"], Names(new ConnectionFilter { Environment = EnvironmentKind.Staging }));
        Assert.Equal(["VENDAS_PROD"], Names(new ConnectionFilter { Environment = EnvironmentKind.Production }));
    }

    [Fact]
    public void Kind_filter()
    {
        Assert.Equal(["VENDAS_DEV", "VENDAS_PROD"], Names(new ConnectionFilter { Kind = DatabaseKind.Oracle }));
        Assert.Equal(["ESTOQUE_HML"], Names(new ConnectionFilter { Kind = DatabaseKind.SqlServer }));
    }

    [Fact]
    public void State_filter_uses_the_clock_so_an_expired_activation_counts_as_inactive()
    {
        Assert.Equal(["VENDAS_DEV"], Names(new ConnectionFilter { Active = true }));
        Assert.Equal(["ESTOQUE_HML", "VENDAS_PROD"], Names(new ConnectionFilter { Active = false }));

        var earlier = Now.AddHours(-2);
        Assert.True(ConnectionSearch.Matches(SalesProd, new ConnectionFilter { Active = true }, earlier));
    }

    [Fact]
    public void Filters_and_query_combine()
    {
        var filter = new ConnectionFilter
        {
            Query = "vendas",
            Kind = DatabaseKind.Oracle,
            Environment = EnvironmentKind.Production,
            Active = false,
        };

        Assert.False(filter.IsEmpty);
        Assert.Equal(["VENDAS_PROD"], Names(filter));
        Assert.Empty(Names(filter with { Active = true }));
        Assert.Empty(Names(filter with { Kind = DatabaseKind.SqlServer }));
        Assert.Equal(["VENDAS_DEV"], Names(filter with { Environment = EnvironmentKind.Development, Active = true }));
    }

    [Theory]
    [InlineData("Produção", "PRODUCAO")]
    [InlineData("ação é ü", "ACAO E U")]
    [InlineData(null, "")]
    [InlineData("", "")]
    public void Normalize_removes_accents_and_upper_cases(string? text, string expected)
    {
        Assert.Equal(expected, ConnectionSearch.Normalize(text));
    }
}
