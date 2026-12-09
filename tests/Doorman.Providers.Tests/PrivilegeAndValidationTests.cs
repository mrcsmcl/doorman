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
