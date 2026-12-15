using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Everything a sampler needs to run one write statement of a request.</summary>
internal sealed record WriteSampleContext(
    DbConnection Connection,
    DbTransaction Transaction,
    ExecutionRequest Request,
    int Index,
    Func<DbDataReader, int, object?> ReadCell,
    CancellationToken CancellationToken)
{
    public SqlStatement Statement => Request.Statements[Index];

    /// <summary>Rows kept before and after; at least 1, since samplers are only called for a positive request.</summary>
    public int SampleRows => Math.Clamp(Request.SampleRows, 1, ExecutionRunner.MaxSampleRows);

    /// <summary>Command timeout of the extra reads: short, so a slow sample gives up instead of using the statement's time.</summary>
    public int ReadTimeoutSeconds =>
        Request.TimeoutSeconds == 0 ? WriteSampler.ReadTimeoutSeconds : Math.Min(Request.TimeoutSeconds, WriteSampler.ReadTimeoutSeconds);
}

/// <summary>
/// Captures a few rows of the table one UPDATE or DELETE changes, before and after, for the write preview.
/// The sample is a convenience: whatever a sampler cannot do safely, it skips, and the statement then runs exactly as
/// <c>runPlain</c> runs it. A sampler runs the statement exactly once (or, after an error that happened before any
/// row was touched, once more as plain), never changes its row count, and lets cancellation and every other error
/// propagate as they would without the sample.
/// </summary>
internal interface IWriteSampler
{
    /// <summary>
    /// Runs the statement of <paramref name="context"/> and returns its result, with <see cref="StatementResult.Sample"/>
    /// set when a sample was taken. <paramref name="runPlain"/> runs the statement the normal way (count only).
    /// </summary>
    Task<StatementResult> RunAsync(WriteSampleContext context, Func<Task<StatementResult>> runPlain);
}

/// <summary>Shared helpers of the samplers.</summary>
internal static class WriteSampler
{
    /// <summary>Upper bound of the command timeout of each extra read, in seconds.</summary>
    public const int ReadTimeoutSeconds = 2;

    /// <summary>Column descriptions of <paramref name="count"/> fields from <paramref name="first"/>.</summary>
    public static ColumnInfo[] Columns(DbDataReader reader, int first, int count)
    {
        var columns = new ColumnInfo[count];
        for (var i = 0; i < count; i++)
        {
            columns[i] = new ColumnInfo(reader.GetName(first + i), reader.GetDataTypeName(first + i));
        }

        return columns;
    }

    /// <summary>Reads <paramref name="count"/> cells from <paramref name="first"/> of the current row.</summary>
    public static object?[] Row(DbDataReader reader, int first, int count, Func<DbDataReader, int, object?> readCell)
    {
        var row = new object?[count];
        for (var i = 0; i < count; i++)
        {
            row[i] = readCell(reader, first + i);
        }

        return row;
    }
}
