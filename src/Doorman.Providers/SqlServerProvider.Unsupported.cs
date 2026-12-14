using Doorman.Core;

namespace Doorman.Providers;

// Contract members of later phases. They are unreachable (no caller, no MCP tool) until their phase implements them.
public sealed partial class SqlServerProvider
{
    /// <inheritdoc />
    public Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Row estimates are not supported yet.");
}