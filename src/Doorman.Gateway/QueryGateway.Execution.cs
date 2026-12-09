namespace Doorman.Gateway;

using System.Data.Common;
using Doorman.Core;

/// <summary>Step 13: running the statements through the provider, with timeout and cancellation.</summary>
public sealed partial class QueryGateway
{
    /// <summary>
    /// Runs the statements and maps provider failures to outcomes. The query is registered with the
    /// activity monitor so the user can cancel it. Touches <see cref="ConnectionProfile.LastUsedAt"/>
    /// once the provider has been called.
    /// </summary>
    private Task<(ExecutionResult? Value, Denial? Failure)> ExecuteAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? maxRows,
        CancellationToken callerToken)
    {
        var rules = profile.Rules;
        var request = new ExecutionRequest
        {
            Statements = analysis.Statements,
            ReadOnly = analysis.IsReadOnly,
            MaxRows = ClampMaxRows(maxRows, rules.MaxRows),
            TimeoutSeconds = rules.TimeoutSeconds,
            MaxAffectedRows = rules.MaxAffectedRows,
        };

        return RunProviderAsync(
            trace,
            profile,
            callerToken,
            (provider, password, token) => provider.ExecuteAsync(profile, password, request, token));
    }

    /// <summary>Asks the provider for the plan of one statement, with the same timeout and cancellation as a query.</summary>
    private Task<(QueryResult? Value, Denial? Failure)> ExplainAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlStatement statement,
        CancellationToken callerToken) =>
        RunProviderAsync(
            trace,
            profile,
            callerToken,
            (provider, password, token) =>
                provider.ExplainAsync(profile, password, statement, profile.Rules.TimeoutSeconds, token));

    private async Task<(T? Value, Denial? Failure)> RunProviderAsync<T>(
        RequestTrace trace,
        ConnectionProfile profile,
        CancellationToken callerToken,
        Func<IDatabaseProvider, string?, CancellationToken, Task<T>> call)
    {
        var rules = profile.Rules;
        var password = DecryptPassword(profile);

        // timeoutCts fires after the connection timeout plus a grace period. It is kept apart from the
        // query token so that a timeout can be told apart from a cancellation by the user.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(rules.TimeoutSeconds + CancelGraceSeconds));
        using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token);

        var running = new RunningQuery
        {
            StartedAt = _clock.GetUtcNow(),
            Client = trace.Client,
            ConnectionName = profile.Name,
            Tool = trace.Tool,
            SqlPreview = Preview(trace.Sql),
        };
        var provider = _providers.Get(profile.Kind);
        using var registration = _activity.BeginQuery(running, queryCts);
        try
        {
            var result = await call(provider, password, queryCts.Token).ConfigureAwait(false);
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            if (!callerToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                return (default, new Denial(
                    RequestOutcome.Failed,
                    BlockReason.Timeout,
                    GatewayMessages.Timeout(profile.Name, rules.TimeoutSeconds),
                    "Timeout"));
            }

            // Cancelled from the "Em uso" screen, or by the caller's token.
            return (default, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled));
        }
        catch (AffectedRowsLimitExceededException ex)
        {
            return (default, new Denial(
                RequestOutcome.Blocked,
                BlockReason.AffectedRowsLimitExceeded,
                GatewayMessages.AffectedRowsLimitExceeded(profile.Name, ex.Actual, ex.Limit)));
        }
        catch (DbException ex)
        {
            return (default, DatabaseFailure(profile.Name, ex));
        }
        finally
        {
            _connections.TouchLastUsed(profile.Id, _clock.GetUtcNow());
        }
    }

    /// <summary>Runs a metadata call (list_tables, describe_table) with the connection timeout.</summary>
    private static async Task<(T? Value, Denial? Failure)> RunMetadataAsync<T>(
        ConnectionProfile profile,
        Func<CancellationToken, Task<T>> call,
        CancellationToken callerToken)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(profile.Rules.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token);
        try
        {
            return (await call(linked.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException)
        {
            if (!callerToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                return (default, new Denial(
                    RequestOutcome.Failed,
                    BlockReason.Timeout,
                    GatewayMessages.Timeout(profile.Name, profile.Rules.TimeoutSeconds),
                    "Timeout"));
            }

            return (default, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled));
        }
        catch (DbException ex)
        {
            return (default, DatabaseFailure(profile.Name, ex));
        }
    }

    private static Denial DatabaseFailure(string connection, DbException ex) =>
        new(
            RequestOutcome.Failed,
            BlockReason.DatabaseError,
            GatewayMessages.DatabaseError(connection, ex.Message),
            DatabaseMessage: ex.Message);
}
