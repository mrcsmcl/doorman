using System.Data.Common;

namespace Doorman.Providers;

/// <summary>What differs between engines in the shared statement loop.</summary>
/// <param name="ReadOnlyStatement">Run first in read-only mode (Oracle: SET TRANSACTION READ ONLY); null when not needed.</param>
/// <param name="ReadCell">Reads one cell of a result set and returns it normalized.</param>
/// <param name="ProcedureResultSets">
/// True: EXEC and code blocks run as readers and the first result set with columns is returned (SQL Server).
/// False: they run with ExecuteNonQuery (Oracle).
/// </param>
internal sealed record ExecutionDialect(
    string? ReadOnlyStatement,
    Func<DbDataReader, int, object?> ReadCell,
    bool ProcedureResultSets);
