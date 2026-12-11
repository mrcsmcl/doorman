namespace Doorman.Gateway;

using Doorman.Core;

// Contract members of later phases. No MCP tool calls them yet; each phase replaces its stub.
public sealed partial class QueryGateway
{
    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<SavedQuerySummary>>> ListSavedQueriesAsync(
        ClientContext client, string? connection, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Saved queries are not supported yet.");

    /// <inheritdoc />
    public Task<GatewayResult<ExecutionResult>> RunSavedQueryAsync(
        ClientContext client, string name, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Saved queries are not supported yet.");
}
