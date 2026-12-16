using System.Data;
using Doorman.Core;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers.Tests;

/// <summary>Saved-query parameters are bound as command parameters, by name, and never put into the SQL text.</summary>
public sealed class ParameterBindingTests
{
    private static readonly IReadOnlyDictionary<string, object?> Values = new Dictionary<string, object?>
    {
        ["CLIENTE_ID"] = 42L,
        ["NOME"] = "x'; DROP TABLE CLIENTES; --",
        ["NAO_USADO"] = "y",
        ["DESDE"] = new DateTime(2026, 1, 31),
        ["OPCIONAL"] = null,
    };

    [Fact]
    public void Oracle_binds_only_the_parameters_the_statement_uses_by_name()
    {
        const string Sql = "SELECT * FROM CLIENTES WHERE ID = :cliente_id AND NOME = :NOME AND D >= :desde AND X = :opcional";
        using var connection = new OracleConnection();
        using var command = DbCommands.Create(connection, Sql, 30);

        DbCommands.BindParameters(command, Sql, Values);

        var oracle = Assert.IsType<OracleCommand>(command);
        Assert.True(oracle.BindByName);
        Assert.Equal(Sql, command.CommandText);
        Assert.Equal(["CLIENTE_ID", "NOME", "DESDE", "OPCIONAL"], command.Parameters.Cast<OracleParameter>().Select(p => p.ParameterName));
        Assert.Equal(42L, command.Parameters["CLIENTE_ID"].Value);
        Assert.Equal("x'; DROP TABLE CLIENTES; --", command.Parameters["NOME"].Value);
        Assert.Equal(new DateTime(2026, 1, 31), command.Parameters["DESDE"].Value);
        Assert.Equal(DBNull.Value, command.Parameters["OPCIONAL"].Value);
    }

    [Fact]
    public void SqlServer_binds_with_the_at_prefix_and_leaves_the_text_alone()
    {
        const string Sql = "SELECT * FROM CLIENTES WHERE ID = @cliente_id AND NOME = @NOME AND D >= @desde AND X = @OPCIONAL";
        using var connection = new SqlConnection();
        using var command = DbCommands.Create(connection, Sql, 30);

        DbCommands.BindParameters(command, Sql, Values);

        Assert.Equal(Sql, command.CommandText);
        Assert.Equal(
            ["@CLIENTE_ID", "@NOME", "@DESDE", "@OPCIONAL"],
            command.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName));
        Assert.Equal(42L, command.Parameters["@CLIENTE_ID"].Value);
        Assert.Equal("x'; DROP TABLE CLIENTES; --", command.Parameters["@NOME"].Value);
        Assert.Equal(DbType.DateTime2, command.Parameters["@DESDE"].DbType);
        Assert.Equal(DBNull.Value, command.Parameters["@OPCIONAL"].Value);
    }

    [Fact]
    public void Nothing_is_bound_when_there_are_no_parameters_or_the_statement_uses_none()
    {
        using var connection = new OracleConnection();
        using var command = DbCommands.Create(connection, "SELECT 1 FROM DUAL", 30);

        DbCommands.BindParameters(command, "SELECT 1 FROM DUAL", new Dictionary<string, object?>());
        DbCommands.BindParameters(command, "SELECT 1 FROM DUAL", Values);

        Assert.Empty(command.Parameters);
    }

    [Theory]
    [InlineData("SELECT :a, :b, :A FROM DUAL", DatabaseKind.Oracle, new[] { "a", "b" })]
    [InlineData("SELECT ':a' FROM DUAL WHERE x = :b", DatabaseKind.Oracle, new[] { "b" })]
    [InlineData("SELECT \"COL:a\" FROM T -- :c\nWHERE x = :d", DatabaseKind.Oracle, new[] { "d" })]
    [InlineData("SELECT /* :a */ :b FROM T", DatabaseKind.Oracle, new[] { "b" })]
    [InlineData("SELECT q'[it's :a]', :b FROM T", DatabaseKind.Oracle, new[] { "b" })]
    [InlineData("BEGIN x := :a; END;", DatabaseKind.Oracle, new[] { "a" })]
    [InlineData("SELECT TO_CHAR(D, 'HH24:MI') FROM T WHERE x = :a", DatabaseKind.Oracle, new[] { "a" })]
    [InlineData("SELECT a@b FROM T WHERE x = :a", DatabaseKind.Oracle, new[] { "a" })]
    [InlineData("SELECT @a, @@ROWCOUNT, @b FROM T", DatabaseKind.SqlServer, new[] { "a", "b" })]
    [InlineData("SELECT '@a', [@b] FROM T WHERE x = @c", DatabaseKind.SqlServer, new[] { "c" })]
    [InlineData("SELECT * FROM T WHERE x = @a -- @b", DatabaseKind.SqlServer, new[] { "a" })]
    [InlineData("SELECT 1", DatabaseKind.SqlServer, new string[0])]
    public void The_scanner_finds_parameters_outside_literals_identifiers_and_comments(
        string sql, DatabaseKind kind, string[] expected) =>
        Assert.Equal(expected, SqlParameterScanner.FindReferenced(sql, kind));
}
