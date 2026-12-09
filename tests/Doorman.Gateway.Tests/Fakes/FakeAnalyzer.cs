namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Returns the analysis registered for an exact SQL string; anything else is a parse error.</summary>
internal sealed class FakeAnalyzer : ISqlAnalyzer
{
    private readonly Dictionary<string, SqlAnalysis> _analyses = new(StringComparer.Ordinal);

    public void Register(string sql, SqlAnalysis analysis) => _analyses[sql] = analysis;

    public SqlAnalysis Analyze(string sql, DatabaseKind dialect) =>
        _analyses.TryGetValue(sql, out var analysis)
            ? analysis
            : Analyses.Invalid("Unrecognized SQL in the test analyzer.", BlockReason.ParseError);
}
