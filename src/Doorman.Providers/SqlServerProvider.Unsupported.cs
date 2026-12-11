using Doorman.Core;

namespace Doorman.Providers;

// Contract members of later phases. They are unreachable (no caller, no MCP tool) until their phase implements them.
public sealed partial class SqlServerProvider
{
    /// <inheritdoc />
    public Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Column search is not supported yet.");

    /// <inheritdoc />
    public Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Reading object source is not supported yet.");

    /// <inheritdoc />
    public Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Row estimates are not supported yet.");
}
