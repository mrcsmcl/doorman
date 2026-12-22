using Doorman.Core;

using SqlAnalysisResult = Doorman.Core.SqlAnalysis;

namespace Doorman.SqlAnalysis;

/// <summary>
/// Splits and classifies SQL text for Oracle, SQL Server, PostgreSQL and MySQL, and maps it to the permissions it needs.
/// Best effort: the database user's own privileges remain the real barrier. Never throws for bad input.
/// </summary>
public sealed class SqlAnalyzer : ISqlAnalyzer
{
    /// <inheritdoc/>
    public SqlAnalysisResult Analyze(string sql, DatabaseKind dialect)
    {
        if (dialect is not (DatabaseKind.Oracle or DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql))
        {
            return Invalid($"SQL analysis is not supported for {dialect} yet.", BlockReason.ParseError);
        }

        try
        {
            return AnalyzeCore(sql, dialect);
        }
        catch (SqlSyntaxException ex)
        {
            return Invalid(ex.Message, BlockReason.ParseError);
        }
        catch (Exception)
        {
            // Anything unexpected is refused, never executed.
            return Invalid("The SQL could not be analyzed.", BlockReason.ParseError);
        }
    }

    private static SqlAnalysisResult AnalyzeCore(string sql, DatabaseKind dialect)
    {
        var tokens = SqlTokenizer.Tokenize(sql, dialect);
        var chunks = StatementSplitter.Split(sql, tokens, dialect);

        var statements = new List<SqlStatement>();
        var permissions = new HashSet<SqlPermission>();
        string? rejection = null;
        foreach (var chunk in chunks)
        {
            if (chunk.IsEmpty)
            {
                continue;
            }

            var classified = FailClosedWithoutTarget(
                StatementClassifier.Classify(ChunkText(sql, chunk, dialect), tokens, chunk, dialect), chunk);
            statements.Add(classified.Statement);
            rejection ??= classified.Rejection;
            AddPermissions(classified.Statement, permissions);
            if (classified.ExtraPermissions is { } extra)
            {
                permissions.UnionWith(extra);
            }
        }

        if (statements.Count == 0)
        {
            return Invalid("No SQL statement found.", BlockReason.ParseError);
        }

        if (statements.Count > 1)
        {
            permissions.Add(SqlPermission.MultipleStatements);
        }

        return new SqlAnalysisResult
        {
            Statements = statements,
            RequiredPermissions = permissions,
            Error = rejection,
            ErrorReason = rejection is null ? null : BlockReason.StatementNotAllowed,
        };
    }

    /// <summary>
    /// An INSERT, UPDATE, DELETE or MERGE that names no object (and no remote one) wrote somewhere the analysis could
    /// not see, so blocked tables and allowed schemas would never be checked: it is refused instead.
    /// </summary>
    private static ClassifiedStatement FailClosedWithoutTarget(ClassifiedStatement classified, Chunk chunk)
    {
        var statement = classified.Statement;
        if (classified.Rejection is not null
            || statement.Kind is not (StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge)
            || statement.ReferencedObjects.Count > 0
            || statement.UsesRemoteObjects)
        {
            return classified;
        }

        var verdict = StatementClassifier.UnknownTarget(statement.Kind, chunk.FirstToken);
        return new ClassifiedStatement(statement with { Kind = verdict.Kind }, verdict.Rejection);
    }

    /// <summary>Original text of a chunk, trimmed. A SQL Server procedural batch loses its trailing ';'; Oracle blocks keep it.</summary>
    private static string ChunkText(string sql, Chunk chunk, DatabaseKind dialect)
    {
        string text = sql.Substring(chunk.TextStart, chunk.TextEnd - chunk.TextStart).Trim();
        if (chunk.Kind == ChunkKind.Block && dialect == DatabaseKind.SqlServer && text.EndsWith(';'))
        {
            text = text[..^1].TrimEnd();
        }

        return text;
    }

    private static void AddPermissions(SqlStatement statement, HashSet<SqlPermission> permissions)
    {
        switch (statement.Kind)
        {
            case StatementKind.Insert:
                permissions.Add(SqlPermission.Insert);
                break;

            case StatementKind.Update:
                permissions.Add(SqlPermission.Update);
                break;

            case StatementKind.Delete:
                permissions.Add(SqlPermission.Delete);
                break;

            case StatementKind.Merge:
                permissions.Add(SqlPermission.Merge);
                break;

            case StatementKind.Ddl:
                permissions.Add(SqlPermission.Ddl);
                break;

            case StatementKind.ProceduralBlock:
            case StatementKind.Execute:
                permissions.Add(SqlPermission.ProceduralCode);
                break;
        }

        if (statement.IsSelectInto)
        {
            permissions.Add(SqlPermission.Ddl);
        }

        if (statement.HasRowLocking)
        {
            permissions.Add(SqlPermission.RowLocking);
        }

        if (statement.UsesRemoteObjects)
        {
            permissions.Add(SqlPermission.RemoteObjects);
        }
    }

    private static SqlAnalysisResult Invalid(string message, BlockReason reason) =>
        new() { Error = message, ErrorReason = reason };
}
