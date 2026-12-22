namespace Doorman.Gateway;

using System.Globalization;
using System.Text;
using Doorman.Core;
using Microsoft.Extensions.Logging;

// Row limit of reads (ConnectionRules.MaxEstimatedRows): run_query, and execute_sql and saved queries that only read,
// ask the optimizer how many rows they would return, after every rule passed and before the approval step.
public sealed partial class QueryGateway
{
    /// <summary>Seconds the whole estimate may take, connection included (less when the connection timeout is shorter).</summary>
    internal const int EstimateTimeoutSeconds = 5;

    /// <summary>
    /// Estimates a read when the connection has a row limit, records the estimate in the trace and says whether it
    /// requires approval: above the limit always, without an estimate only when
    /// <see cref="ConnectionRules.EstimateFailureAction"/> says so. Fails only when the request was cancelled meanwhile.
    /// </summary>
    private async Task<(bool RequiresApproval, Denial? Failure)> CheckEstimateAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken callerToken)
    {
        if (profile.Rules.MaxEstimatedRows is not { } limit || !analysis.IsReadOnly)
        {
            return (false, null);
        }

        var (rows, failure) = await EstimateRowsAsync(trace, profile, analysis, parameters, callerToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return (false, failure);
        }

        trace.EstimatedRows = rows;
        return (rows is { } estimated
            ? estimated > limit
            : profile.Rules.EstimateFailureAction == EstimateFailureAction.AskApproval, null);
    }

    /// <summary>
    /// Rows the optimizer expects from all the statements together, as the main user; null when any of them has no
    /// estimate (database error, timeout, engine without estimates). Nothing is executed. The wait is bounded by
    /// <see cref="EstimateTimeoutSeconds"/> even if the provider is slow to react to the cancellation. Shown in
    /// "Em uso"; cancelling it there, or by the caller, ends the request.
    /// </summary>
    private async Task<(long? Rows, Denial? Cancelled)> EstimateRowsAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken callerToken)
    {
        var seconds = Math.Clamp(profile.Rules.TimeoutSeconds, 1, EstimateTimeoutSeconds);
        var target = ConnectionCredentials.ForReads(profile);
        var password = DecryptPassword(target);

        // cancelCts: the caller or "Em uso". boundedCts, what ends the wait: that or the timeout.
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), _clock);
        using var boundedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelCts.Token, timeoutCts.Token);
        using var registration = _activity.BeginQuery(
            new RunningQuery
            {
                StartedAt = _clock.GetUtcNow(),
                Client = trace.Client,
                ConnectionName = profile.Name,
                Tool = trace.Tool,
                SqlPreview = Preview(trace.Sql),
            },
            cancelCts);

        long? total = 0;
        try
        {
            var provider = _providers.Get(profile.Kind);
            foreach (var statement in analysis.Statements)
            {
                var estimate = StatementToEstimate(statement, profile.Kind, parameters) is { } plannable
                    ? await BoundedAsync(
                        token => provider.EstimateRowsAsync(target, password, plannable, seconds, token),
                        boundedCts.Token).ConfigureAwait(false)
                    : null;
                if (estimate is not { } rows)
                {
                    total = null;
                    break;
                }

                total = rows >= long.MaxValue - total ? long.MaxValue : total + Math.Max(0, rows);
            }
        }
        catch (Exception ex)
        {
            // Only the type is logged: exception messages may echo database content.
            _logger.LogDebug("The row estimate failed with {ExceptionType}.", ex.GetType().FullName);
            total = null;
        }
        finally
        {
            _connections.TouchLastUsed(profile.Id, _clock.GetUtcNow());
        }

        return cancelCts.IsCancellationRequested
            ? (null, new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled))
            : (total, null);
    }

    /// <summary>
    /// Waits for the call no longer than <paramref name="bound"/> allows, even when a driver blocks its thread while
    /// connecting or cancelling: the call runs on the pool with a token of its own, cancelled without waiting for the
    /// callbacks. An abandoned call has its later failure observed.
    /// </summary>
    private static async Task<long?> BoundedAsync(Func<CancellationToken, Task<long?>> estimate, CancellationToken bound)
    {
        // Neither linked to the bound nor disposed: an abandoned call may still be using it.
        var providerCts = new CancellationTokenSource();
        var call = Task.Run(() => estimate(providerCts.Token), CancellationToken.None);
        _ = call.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            return await call.WaitAsync(bound).ConfigureAwait(false);
        }
        finally
        {
            if (!call.IsCompleted)
            {
                _ = providerCts.CancelAsync();
            }
        }
    }

    /// <summary>
    /// The statement as the optimizer can plan it. The estimate has no parameter values, so for a saved query with
    /// parameters: Oracle plans the text with its binds unbound; SQL Server needs them declared, with the types the
    /// execution binds and never the values. Other engines cannot plan the text as it is (PostgreSQL would read
    /// <c>@name</c> as an operator on a column): null, no estimate.
    /// </summary>
    private static SqlStatement? StatementToEstimate(
        SqlStatement statement, DatabaseKind kind, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0 || kind == DatabaseKind.Oracle)
        {
            return statement;
        }

        if (kind != DatabaseKind.SqlServer || !parameters.Keys.All(IsPlainName))
        {
            return null;
        }

        var text = new StringBuilder("DECLARE ");
        text.AppendJoin(", ", parameters.Select(parameter => string.Create(
            CultureInfo.InvariantCulture, $"@{parameter.Key} {SqlServerType(parameter.Value)}")));
        text.Append(";\n").Append(statement.Text);
        return statement with { Text = text.ToString() };
    }

    private static string SqlServerType(object? value) => value switch
    {
        long => "bigint",
        decimal => "decimal(38, 10)",
        DateTime => "datetime2",
        _ => "nvarchar(4000)",
    };

    /// <summary>Names go into the text of the estimate, so only letters, digits and '_' are accepted.</summary>
    private static bool IsPlainName(string name) =>
        name.Length is > 0 and <= 127 && name.All(c => char.IsLetterOrDigit(c) || c == '_');
}
