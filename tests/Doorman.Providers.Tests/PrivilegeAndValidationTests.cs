using Doorman.Core;

namespace Doorman.Providers.Tests;

public sealed class PrivilegeAndValidationTests
{
    [Theory]
    [InlineData("INSERT ANY TABLE", true)]
    [InlineData("UPDATE ANY TABLE", true)]
    [InlineData("DELETE ANY TABLE", true)]
    [InlineData("CREATE ANY TABLE", true)]
    [InlineData("ALTER ANY TABLE", true)]
    [InlineData("DROP ANY TABLE", true)]
    [InlineData("EXECUTE ANY PROCEDURE", true)]
    [InlineData("CREATE TABLE", true)]
    [InlineData("CREATE PROCEDURE", true)]
    [InlineData("create any view", true)]
    [InlineData("CREATE SESSION", false)]
    [InlineData("SELECT ANY TABLE", false)]
    [InlineData("CREATE VIEW", false)]
    [InlineData("GRANT ANY PRIVILEGE", false)]
    [InlineData("", false)]
    public void IsWritePrivilege_RecognizesWriteGrants(string privilege, bool expected)
    {
        Assert.Equal(expected, OraclePrivilegeRules.IsWritePrivilege(privilege));
    }

    [Theory]
    [InlineData("DBA", true)]
    [InlineData("resource", true)]
    [InlineData("CONNECT", false)]
    [InlineData("SELECT_CATALOG_ROLE", false)]
    public void IsWriteRole_RecognizesDbaAndResource(string role, bool expected)
    {
        Assert.Equal(expected, OraclePrivilegeRules.IsWriteRole(role));
    }

    [Fact]
    public void Validate_RejectsTransactionControl()
    {
        var request = Request(StatementKind.TransactionControl);

        Assert.Throws<ArgumentException>(() => ExecutionRunner.Validate(request));
    }

    [Fact]
    public void Validate_RejectsOtherStatements()
    {
        var request = Request(StatementKind.Select, StatementKind.Other);

        Assert.Throws<ArgumentException>(() => ExecutionRunner.Validate(request));
    }

    [Fact]
    public void Validate_RejectsEmptyRequest()
    {
        var request = new ExecutionRequest { Statements = [] };

        Assert.Throws<ArgumentException>(() => ExecutionRunner.Validate(request));
    }

    [Fact]
    public void Validate_AcceptsNormalStatements()
    {
        var request = Request(StatementKind.Select, StatementKind.Insert, StatementKind.ProceduralBlock);

        ExecutionRunner.Validate(request);
    }

    [Fact]
    public void Validate_AcceptsBoundParameters()
    {
        var request = Request(StatementKind.Select) with
        {
            Parameters = new Dictionary<string, object?> { ["id"] = 1, ["NOME_2"] = null },
        };

        ExecutionRunner.Validate(request);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1id")]
    [InlineData("a b")]
    [InlineData("a;DROP")]
    [InlineData("@id")]
    [InlineData(":id")]
    public void Validate_RejectsParameterNamesThatAreNotPlainIdentifiers(string name)
    {
        var request = Request(StatementKind.Select) with
        {
            Parameters = new Dictionary<string, object?> { [name] = 1 },
        };

        Assert.Throws<ArgumentException>(() => ExecutionRunner.Validate(request));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(ExecutionRunner.MaxSampleRows)]
    public void Validate_AcceptsSampleRowsUpToTheLimit(int sampleRows)
    {
        var request = Request(StatementKind.Update) with { SampleRows = sampleRows };

        ExecutionRunner.ValidateWriteOnly(request);
        ExecutionRunner.Validate(request);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(ExecutionRunner.MaxSampleRows + 1)]
    public void Validate_RejectsSampleRowsOutOfRange(int sampleRows)
    {
        var request = Request(StatementKind.Update) with { SampleRows = sampleRows };

        Assert.Throws<ArgumentOutOfRangeException>(() => ExecutionRunner.ValidateWriteOnly(request));
    }

    public static TheoryData<IDatabaseProvider> Providers => new() { new OracleProvider(), new SqlServerProvider() };

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Providers_refuse_an_out_of_range_sample_before_connecting(IDatabaseProvider provider)
    {
        var profile = new ConnectionProfile { Name = "X", DataSource = "db.local" };
        var withSample = Request(StatementKind.Update) with { ReadOnly = false, SampleRows = -1 };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.ExecuteAsync(profile, null, withSample, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            provider.ExecuteWithConfirmationAsync(profile, null, withSample, (_, _) => Task.FromResult(true), default));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Providers_refuse_a_negative_estimate_timeout_before_connecting(IDatabaseProvider provider)
    {
        var profile = new ConnectionProfile { Name = "X", DataSource = "db.local" };
        var statement = new SqlStatement { Text = "SELECT 1", Kind = StatementKind.Select };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.EstimateRowsAsync(profile, null, statement, -1, default));
    }

    [Fact]
    public void CountsAsAffected_OnlyForDml()
    {
        Assert.True(ExecutionRunner.CountsAsAffected(StatementKind.Insert));
        Assert.True(ExecutionRunner.CountsAsAffected(StatementKind.Update));
        Assert.True(ExecutionRunner.CountsAsAffected(StatementKind.Delete));
        Assert.True(ExecutionRunner.CountsAsAffected(StatementKind.Merge));
        Assert.False(ExecutionRunner.CountsAsAffected(StatementKind.Ddl));
        Assert.False(ExecutionRunner.CountsAsAffected(StatementKind.ProceduralBlock));
        Assert.False(ExecutionRunner.CountsAsAffected(StatementKind.Select));
    }

    private static ExecutionRequest Request(params StatementKind[] kinds) => new()
    {
        Statements = kinds.Select(k => new SqlStatement { Text = "X", Kind = k }).ToList(),
    };
}
