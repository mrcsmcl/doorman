using Doorman.Core;

using SqlResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>Shared helpers for the analyzer tests.</summary>
internal static class SqlTestHelper
{
    private static readonly SqlAnalyzer Analyzer = new();

    public static SqlResult Oracle(string sql) => Analyzer.Analyze(sql, DatabaseKind.Oracle);

    public static SqlResult SqlServer(string sql) => Analyzer.Analyze(sql, DatabaseKind.SqlServer);

    public static SqlResult Postgres(string sql) => Analyzer.Analyze(sql, DatabaseKind.PostgreSql);

    public static SqlResult MySql(string sql) => Analyzer.Analyze(sql, DatabaseKind.MySql);

    public static StatementKind[] Kinds(SqlResult result) =>
        result.Statements.Select(s => s.Kind).ToArray();

    public static SqlPermission[] Perms(SqlResult result) =>
        result.RequiredPermissions.OrderBy(p => p).ToArray();

    /// <summary>References of the first statement.</summary>
    public static string[] Refs(SqlResult result) =>
        result.Statements[0].ReferencedObjects.ToArray();

    /// <summary>Asserts a valid result with exactly one statement of the given kind.</summary>
    public static void AssertSingle(SqlResult result, StatementKind kind)
    {
        Assert.True(result.IsValid, result.Error);
        Assert.Equal(new[] { kind }, Kinds(result));
    }
}
