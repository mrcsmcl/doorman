namespace Doorman.Gateway;

using Doorman.Core;

// list_saved_queries and run_saved_query. A saved query goes through the same steps as execute_sql: the SQL is
// analysed again on every run, and rules, permissions, read-only clients and approval apply as for any SQL.
public sealed partial class QueryGateway
{
    /// <summary>MCP tool name for list_saved_queries.</summary>
    internal const string ListSavedQueriesTool = "list_saved_queries";

    /// <summary>MCP tool name for run_saved_query.</summary>
    internal const string RunSavedQueryTool = "run_saved_query";

    /// <inheritdoc />
    public Task<GatewayResult<IReadOnlyList<SavedQuerySummary>>> ListSavedQueriesAsync(
        ClientContext client, string? connection, CancellationToken cancellationToken) =>
        RunToolAsync<IReadOnlyList<SavedQuerySummary>>(ListSavedQueriesTool, client, cancellationToken, trace =>
        {
            var denial = CheckVaultAndControl();
            if (denial is not null)
            {
                return Task.FromResult(Fail<IReadOnlyList<SavedQuerySummary>>(trace, denial));
            }

            var now = _clock.GetUtcNow();
            ConnectionProfile? only = null;
            if (!string.IsNullOrWhiteSpace(connection))
            {
                only = _connections.GetByName(connection.Trim());
                if (only is null)
                {
                    return Task.FromResult(Fail<IReadOnlyList<SavedQuerySummary>>(trace, new Denial(
                        RequestOutcome.Blocked, BlockReason.UnknownConnection, GatewayMessages.UnknownConnection(connection))));
                }

                trace.UseConnection(only);
                if (!only.IsActiveAt(now))
                {
                    return Task.FromResult(Fail<IReadOnlyList<SavedQuerySummary>>(trace, new Denial(
                        RequestOutcome.Blocked, BlockReason.ConnectionDisabled, GatewayMessages.ConnectionDisabled(only.Name))));
                }

                if (!client.MayUse(only.Id))
                {
                    return Task.FromResult(Fail<IReadOnlyList<SavedQuerySummary>>(trace, new Denial(
                        RequestOutcome.Blocked, BlockReason.ClientNotAllowed, GatewayMessages.ClientNotAllowed(only.Name))));
                }
            }

            var usable = _connections.GetAll()
                .Where(profile => profile.IsActiveAt(now) && client.MayUse(profile.Id))
                .ToDictionary(profile => profile.Id);

            // The SQL stays in Doorman: the AI only learns the name, the description and how to call it.
            var summaries = _savedQueries.List()
                .Where(query => usable.ContainsKey(query.ConnectionId) && (only is null || query.ConnectionId == only.Id))
                .Select(query => new SavedQuerySummary(
                    query.Name, query.Description, usable[query.ConnectionId].Name, query.Parameters))
                .ToArray();

            return Task.FromResult(Succeed<IReadOnlyList<SavedQuerySummary>>(trace, summaries, summaries.Length, null));
        });

    /// <inheritdoc />
    public Task<GatewayResult<ExecutionResult>> RunSavedQueryAsync(
        ClientContext client, string name, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken) =>
        RunToolAsync<ExecutionResult>(RunSavedQueryTool, client, cancellationToken, async trace =>
        {
            var denial = CheckVaultAndControl();
            if (denial is not null)
            {
                return Fail<ExecutionResult>(trace, denial);
            }

            var query = string.IsNullOrWhiteSpace(name) ? null : _savedQueries.Get(name.Trim());
            var owner = query is null ? null : _connections.GetById(query.ConnectionId);

            // A client that may not use the connection must not learn that the query exists.
            if (query is null || (owner is not null && !client.MayUse(owner.Id)))
            {
                return Fail<ExecutionResult>(trace, SavedQueryInvalid(GatewayMessages.SavedQueryNotFound(name ?? string.Empty)));
            }

            if (owner is null)
            {
                return Fail<ExecutionResult>(trace, SavedQueryInvalid(GatewayMessages.SavedQueryConnectionMissing(query.Name)));
            }

            denial = CheckConnection(trace, client, owner.Name, out var profile);
            if (denial is not null || profile is null)
            {
                return Fail<ExecutionResult>(trace, denial ?? InternalFailure());
            }

            var (values, error) = SavedQueryBinder.Bind(query, parameters ?? new Dictionary<string, object?>());
            if (values is null)
            {
                return Fail<ExecutionResult>(trace, SavedQueryInvalid(error ?? GatewayMessages.Unexpected));
            }

            trace.Sql = query.Sql;
            var analysis = _analyzer.Analyze(query.Sql, profile.Kind);
            trace.SetStatements(analysis);

            denial = CheckStatements(profile, client, analysis, singleSelectMessage: null);
            if (denial is not null)
            {
                return Fail<ExecutionResult>(trace, denial);
            }

            var (execution, failure) = await ApproveAndExecuteAsync(
                trace,
                client,
                profile,
                analysis,
                maxRows: null,
                cancellationToken,
                values,
                waiveApproval: SavedQueryBinder.SkipsApproval(query)).ConfigureAwait(false);
            if (failure is not null || execution is null)
            {
                return Fail<ExecutionResult>(trace, failure ?? InternalFailure());
            }

            return SucceedWithExecution(trace, profile, execution);
        });

    private static Denial SavedQueryInvalid(string message) =>
        new(RequestOutcome.Blocked, BlockReason.SavedQueryInvalid, message);
}
