using System.Data.Common;

namespace Doorman.Providers;

/// <summary>What differs between engines in the shared statement loop.</summary>
/// <param name="ReadOnlyStatement">Run first in read-only mode (Oracle: SET TRANSACTION READ ONLY); null when not needed.</param>
/// <param name="ReadCell">Reads one cell of a result set and returns it normalized.</param>
/// <param name="ProcedureResultSets">
/// True: EXEC and code blocks run as readers and the first result set with columns is returned (SQL Server).
/// False: they run with ExecuteNonQuery (Oracle).
/// </param>
/// <param name="CancelTruncatedReads">
/// True: a read cut at the row limit cancels the command so the server stops sending rows (SQL Server).
/// False: the remaining rows are read and discarded when the reader closes (PostgreSQL, where a cancel aborts the
/// whole transaction and can reach the next command if it arrives late).
/// </param>
internal sealed record ExecutionDialect(
    string? ReadOnlyStatement,
    Func<DbDataReader, int, object?> ReadCell,
    bool ProcedureResultSets,
    bool CancelTruncatedReads = true);
