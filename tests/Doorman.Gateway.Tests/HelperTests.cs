namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway;
using Microsoft.Extensions.Time.Testing;

/// <summary>Wildcard matching, object rules, column masking, the pause switch and the rate limiter.</summary>
public sealed class HelperTests
{
    [Theory]
    [InlineData("*CPF*", "NU_CPF_TITULAR", true)]
    [InlineData("*cpf*", "cpf", true)]
    [InlineData("NOME", "nome", true)]
    [InlineData("NOME", "NOMEPAI", false)]
    [InlineData("*EMAIL*", "DS_EMAIL", true)]
    [InlineData("*CPF*", "CPF", true)]
    [InlineData("*CPF*", "CONSULTA", false)]
    [InlineData("A*B", "AXXB", true)]
    [InlineData("A*B", "AXXC", false)]
    public void Wildcard_matching_is_case_insensitive_and_matches_the_full_name(string pattern, string text, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(pattern, text));
    }

    [Theory]
    [InlineData("T", "T", true)]
    [InlineData("T", "S.T", true)]
    [InlineData("S.T", "S.T", true)]
    [InlineData("S.T", "T", false)]
    [InlineData("S.T", "D.S.T", true)]
    [InlineData("S.T", "D.X.T", false)]
    [InlineData("LOG_*", "SALES.LOG_ACESSO", true)]
    public void Dotted_patterns_match_the_last_parts_of_the_name(string pattern, string name, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.MatchesTail(pattern, name.Split('.')));
    }

    [Theory]
    [InlineData("SALES.CLIENTES", null)]
    [InlineData("HR.CLIENTES", BlockReason.SchemaNotAllowed)]
    [InlineData("DB.HR.CLIENTES", BlockReason.SchemaNotAllowed)]
    [InlineData("SALES.LOG_ACESSO", BlockReason.TableBlocked)]
    [InlineData("CLIENTES", null)]
    [InlineData("LOG_ACESSO", BlockReason.TableBlocked)]
    public void Object_rules_check_schema_and_blocked_tables(string objectName, BlockReason? expected)
    {
        var rules = new ConnectionRules { AllowedSchemas = ["SALES"], BlockedTables = ["LOG_*"] };

        Assert.Equal(expected, ObjectRules.Check(rules, objectName));
    }

    [Fact]
    public void Column_masker_returns_a_copy_and_fills_masked_columns()
    {
        var original = new object?[][] { new object?[] { "12345678900", "Ana", 7L }, new object?[] { null, "Bia", 8L } };
        var input = new QueryResult
        {
            Columns = [new ColumnInfo("NU_CPF", "VARCHAR2"), new ColumnInfo("NOME", "VARCHAR2"), new ColumnInfo("ID", "NUMBER")],
            Rows = original,
            Truncated = true,
        };

        var masked = ColumnMasker.Apply(input, ConnectionRules.DefaultMaskedColumnPatterns);

        Assert.Equal(new[] { "NU_CPF", "NOME" }, masked.MaskedColumns);
        Assert.True(masked.Truncated);
        Assert.Equal(new object?[] { "***", "***", 7L }, masked.Rows[0]);
        Assert.Equal(new object?[] { null, "***", 8L }, masked.Rows[1]);
        Assert.Equal(new object?[] { "12345678900", "Ana", 7L }, original[0]);
        Assert.NotSame(original[0], masked.Rows[0]);
    }

    [Fact]
    public void Column_masker_with_no_matching_column_leaves_rows_and_lists_nothing()
    {
        var input = new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER")],
            Rows = [[1L]],
        };

        var masked = ColumnMasker.Apply(input, ConnectionRules.DefaultMaskedColumnPatterns);

        Assert.Empty(masked.MaskedColumns);
        Assert.Equal(new object?[] { 1L }, masked.Rows[0]);
    }

    [Fact]
    public void Gateway_control_raises_changed_only_on_real_changes()
    {
        var control = new GatewayControl();
        var changes = 0;
        control.Changed += (_, _) => changes++;

        control.Resume();
        Assert.False(control.IsPaused);
        Assert.Equal(0, changes);

        control.Pause();
        control.Pause();
        Assert.True(control.IsPaused);
        Assert.Equal(1, changes);

        control.Resume();
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Rate_limiter_counts_only_accepted_requests_in_a_sliding_minute()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var limiter = new RateLimiter(time);
        var id = Guid.NewGuid();

        Assert.True(limiter.TryAcquire(id, 2));
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(limiter.TryAcquire(id, 2));
        Assert.False(limiter.TryAcquire(id, 2));
        Assert.True(limiter.TryAcquire(Guid.NewGuid(), 2));

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(limiter.TryAcquire(id, 2));
        Assert.False(limiter.TryAcquire(id, 2));
    }
}
