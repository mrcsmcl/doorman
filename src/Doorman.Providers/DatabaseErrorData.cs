using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers;

/// <summary>
/// Where a database error happened, written into <see cref="Exception.Data"/> of the <see cref="DbException"/> a provider
/// lets through, so callers that know nothing of the drivers (the Console) can point at it. The keys are plain strings;
/// <c>Doorman.Gateway.ConsoleService</c> reads the same ones.
/// </summary>
public static partial class DatabaseErrorData
{
    /// <summary>0-based index of the statement of the request that failed (int).</summary>
    public const string StatementIndex = "Doorman.StatementIndex";

    /// <summary>1-based line, within the statement text, the database pointed at (int). SQL Server, PL/SQL and MySQL syntax errors.</summary>
    public const string Line = "Doorman.ErrorLine";

    /// <summary>1-based character, within the statement text, the database pointed at (int). PostgreSQL.</summary>
    public const string Position = "Doorman.ErrorPosition";

    /// <summary>Records the statement and what the driver says about the place. Always false, for use in a catch filter.</summary>
    internal static bool Annotate(DbException exception, int statementIndex)
    {
        try
        {
            exception.Data[StatementIndex] = statementIndex;
            switch (exception)
            {
                case SqlException sql when sql.LineNumber > 0:
                    exception.Data[Line] = sql.LineNumber;
                    break;

                case PostgresException postgres when postgres.Position > 0:
                    exception.Data[Position] = postgres.Position;
                    break;

                case MySqlException { ErrorCode: MySqlErrorCode.ParseError } mySql when MySqlLineOf(mySql.Message) is { } mySqlLine:
                    exception.Data[Line] = mySqlLine;
                    break;

                case OracleException oracle when PlSqlLineOf(oracle.Message) is { } line:
                    exception.Data[Line] = line;
                    break;
            }
        }
        catch (Exception)
        {
            // Best effort: the original error is what matters.
        }

        return false;
    }

    /// <summary>The line of "ORA-06550: line 3, column 7:" (a PL/SQL error), or null.</summary>
    internal static int? PlSqlLineOf(string message) =>
        PlSqlLine().Match(message) is { Success: true } match
        && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var line)
        && line > 0
            ? line
            : null;

    /// <summary>The line of "... near 'x' at line 3" (a MySQL syntax error), or null.</summary>
    internal static int? MySqlLineOf(string message) =>
        MySqlLine().Match(message) is { Success: true } match
        && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var line)
        && line > 0
            ? line
            : null;

    [GeneratedRegex(@"\bat line (\d{1,9})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MySqlLine();

    /// <summary>"ORA-06550: line 3, column 7:" of a PL/SQL compilation error.</summary>
    [GeneratedRegex(@"\bline (\d{1,9}), column \d{1,9}", RegexOptions.CultureInvariant)]
    private static partial Regex PlSqlLine();
}
