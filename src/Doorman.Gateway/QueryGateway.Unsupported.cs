namespace Doorman.Gateway;

using Doorman.Core;

// Contract members of later phases. No MCP tool calls them yet; each phase replaces its stub.
public sealed partial class QueryGateway
{
    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<ColumnMatch>>> FindColumnsAsync(
        ClientContext client, string connection, string pattern, string? schema, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Column search is not supported yet.");

    /// <inheritdoc />
    public Task<GatewayResult<ObjectSource>> GetSourceAsync(
        ClientContext client, string connection, string objectName, int startLine, int maxLines,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Reading object source is not supported yet.");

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
