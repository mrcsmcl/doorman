using Doorman.Core;

namespace Doorman.Providers.Tests;

/// <summary>Which parameters the Console asks values for, which names can be bound, and where a PL/SQL error points.</summary>
public sealed class ConsoleParameterTests
{
    [Theory]
    [InlineData(DatabaseKind.Oracle, "SELECT * FROM T WHERE A = :id AND B = :Nome AND C = ':nao' -- :comentario", new[] { "id", "Nome" })]
    [InlineData(DatabaseKind.SqlServer, "SELECT * FROM T WHERE A = @id AND B = @@ROWCOUNT AND [@x] = 1", new[] { "id" })]
    [InlineData(DatabaseKind.PostgreSql, "SELECT * FROM T WHERE A = @id AND B @> '{1}' AND C = $1", new[] { "id" })]
    [InlineData(DatabaseKind.SqlServer, "DECLARE @a INT = 1, @b VARCHAR(10);\nSELECT @a, @b, @c", new[] { "c" })]
    [InlineData(DatabaseKind.SqlServer, "DECLARE @a INT,\n        @b INT\nSELECT @a + @b + @d", new[] { "d" })]
    [InlineData(DatabaseKind.SqlServer, "DECLARE @t TABLE (X INT)\nINSERT INTO @t SELECT X FROM T WHERE Y = @y", new[] { "y" })]
    [InlineData(DatabaseKind.Oracle, "CREATE OR REPLACE TRIGGER TR BEFORE UPDATE ON T FOR EACH ROW BEGIN :NEW.A := :old.A; END;", new string[0])]
    [InlineData(DatabaseKind.Oracle, "SELECT :NEW FROM DUAL", new[] { "NEW" })]
    public void Prompted_parameters_leave_out_what_the_SQL_defines(DatabaseKind kind, string sql, string[] expected)
    {
        Assert.Equal(expected, SqlParameterScanner.FindPrompted(sql, kind));
    }

    [Theory]
    [InlineData("id", true)]
    [InlineData("_x1", true)]
    [InlineData("1x", false)]
    [InlineData("a#b", false)]
    [InlineData("a$b", false)]
    [InlineData("ação", false)]
    [InlineData("", false)]
    public void Only_plain_identifiers_can_be_bound(string name, bool bindable)
    {
        Assert.Equal(bindable, SqlParameterScanner.IsBindableName(name));
    }

    [Theory]
    [InlineData("ORA-06550: line 3, column 7:\nPLS-00201: identifier 'X' must be declared", 3)]
    [InlineData("ORA-00942: table or view does not exist", null)]
    public void PlSql_errors_say_their_line(string message, int? line)
    {
        Assert.Equal(line, DatabaseErrorData.PlSqlLineOf(message));
    }
}
