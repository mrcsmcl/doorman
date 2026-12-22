using System.Text;
using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// SQL Server system functions that make a statement code: they return the data of a table given by number (statistics,
/// full-text index, transaction log), describe a query given as text, or read files of the server.
/// </summary>
internal static class SqlServerFunctions
{
    private static readonly HashSet<string> ReachOutside = new(StringComparer.Ordinal)
    {
        "DM_DB_STATS_HISTOGRAM", "DM_EXEC_DESCRIBE_FIRST_RESULT_SET", "DM_FTS_INDEX_KEYWORDS",
        "DM_FTS_INDEX_KEYWORDS_BY_DOCUMENT", "DM_FTS_INDEX_KEYWORDS_BY_PROPERTY", "DM_FTS_INDEX_KEYWORDS_POSITION_BY_DOCUMENT",
        "DM_OS_ENUMERATE_FILESYSTEM", "DM_OS_FILE_EXISTS", "FN_DBLOG", "FN_DBLOG_XTP", "FN_DBSLOG", "FN_DUMP_DBLOG",
        "FN_DUMP_DBLOG_XTP", "FN_FULL_DBLOG", "FN_GET_AUDIT_FILE", "FN_GET_AUDIT_FILE_V2", "FN_TRACE_GETTABLE",
        "FN_XE_FILE_TARGET_READ_FILE",
    };

    /// <summary>Whether a query or a write calls one of them, with any schema: only the system has these names.</summary>
    public static bool CallsCode(IReadOnlyList<Token> t, int first, int end)
    {
        for (int k = first + 1; k < end; k++)
        {
            if (t[k].IsPunctuation('(') && t[k - 1].IsIdentifier
                && ReachOutside.Contains(ReferenceCollector.NormalizeIdentifier(t[k - 1], DatabaseKind.SqlServer)
                    .Normalize(NormalizationForm.FormKC).ToUpperInvariant()))
            {
                return true;
            }
        }

        return false;
    }
}
