namespace Doorman.Gateway;

using System.Data.Common;
using Doorman.Core;

/// <summary>Step 13: running the statements through the provider, with timeout and cancellation.</summary>
public sealed partial class QueryGateway
{
    /// <summary>Rows the write preview shows before and after a single UPDATE or DELETE.</summary>
    internal const int PreviewSampleRows = 5;

    /// <summary>Builds the provider request for the analysed statements, with the connection's limits.</summary>
    private static ExecutionRequest BuildRequest(
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? maxRows,
        IReadOnlyDictionary<string, object?>? parameters = null) =>
        new()
        {
            Statements = analysis.Statements,
            ReadOnly = analysis.IsReadOnly,
            MaxRows = ClampMaxRows(maxRows, profile.Rules.MaxRows),
            TimeoutSeconds = profile.Rules.TimeoutSeconds,
            MaxAffectedRows = profile.Rules.MaxAffectedRows,
            Parameters = parameters ?? new Dictionary<string, object?>(),
        };

    /// <summary>
    /// Runs the statements and maps provider failures to outcomes. The query is registered with the
    /// activity monitor so the user can cancel it. Touches <see cref="ConnectionProfile.LastUsedAt"/>
    /// once the provider has been called. A read-only request runs as the main user, anything else as the
    /// write user when the connection has one (<see cref="ConnectionCredentials"/>); callers reach this only
    /// after the permission and approval steps.
    /// </summary>
    private Task<(ExecutionResult? Value, Denial? Failure)> ExecuteAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? maxRows,
        CancellationToken callerToken,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var request = BuildRequest(profile, analysis, maxRows, parameters);
        return RunProviderAsync(
            trace,
            profile,
            ConnectionCredentials.For(profile, request.ReadOnly),
            callerToken,
            (provider, target, password, token, _) => provider.ExecuteAsync(target, password, request, token));
    }

    /// <summary>
    /// Write preview: the provider runs the statements in an open transaction, then the user is asked with the
    /// affected-row count; approve commits, anything else rolls back. The affected-rows limit is enforced by the
    /// provider before the user is asked. The statement timeout covers the statements and the commit, never the
    /// wait for the answer: <see cref="StatementDeadline"/> is suspended for the wait, which is bounded by the
    /// approval's expiry and by the caller's / "Em uso" cancellation only. Previews only hold writes, so they run
    /// as the write user when the connection has one. A request of one statement also asks the provider for a
    /// sample of the rows (<see cref="PreviewSampleRows"/> before and after, when the engine can take it), which the
    /// approval shows masked like any result; the sample never reaches the AI nor the history.
    /// </summary>
    private async Task<(ExecutionResult? Value, Denial? Failure)> ExecuteWithPreviewAsync(
        RequestTrace trace,
        ClientContext client,
        ConnectionProfile profile,
        SqlAnalysis analysis,
        int? maxRows,
        CancellationToken callerToken,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var request = BuildRequest(profile, analysis, maxRows, parameters) with
        {
            // One statement, one table: in a batch, rows of one statement would pass for the whole change.
            SampleRows = analysis.Statements.Count == 1 ? PreviewSampleRows : 0,
        };
        ApprovalDecision? decision = null;
        var waited = false;

        // Known up front so the confirmation callback can mark this query as waiting for the user.
        var runningId = Guid.NewGuid();

        var (result, failure) = await RunProviderAsync(
            trace,
            profile,
            ConnectionCredentials.For(profile, request.ReadOnly),
            callerToken,
            runningId,
            (provider, target, password, token, deadline) => provider.ExecuteWithConfirmationAsync(
                target,
                password,
                request,
                async (executed, ct) =>
                {
                    // The statements are done. If their window already elapsed the call is being cancelled:
                    // throw, so the provider rolls back and the failure is reported as a timeout.
                    if (!deadline.Suspend())
                    {
                        throw new OperationCanceledException(ct);
                    }

                    var affected = executed.Statements.Sum(statement => statement.AffectedRows ?? 0);
                    var approval = NewApprovalRequest(trace, client, profile, analysis, affected) with
                    {
                        Sample = MaskedSample(profile, executed),
                    };

                    // A grant commits at once: the affected-rows limit was already enforced by the provider.
                    if (ApprovedByGrant(trace, approval))
                    {
                        decision = ApprovalDecision.Approved;
                    }
                    else
                    {
                        waited = true;

                        // While the user decides, "Em uso" shows only the approval, not this query as well.
                        _activity.SetState(runningId, RunningQueryState.AwaitingApproval);
                        try
                        {
                            decision = await _approvals.RequestAsync(approval, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _activity.SetState(runningId, RunningQueryState.Running);
                        }
                    }

                    if (decision == ApprovalDecision.Cancelled)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    // Fresh window for the commit.
                    deadline.Resume();
                    return decision == ApprovalDecision.Approved;
                },
                token)).ConfigureAwait(false);

        if (failure is not null)
        {
            // Cancelled while the user was deciding: say that nothing was changed.
            return waited && failure.Reason == BlockReason.CancelledByUser
                ? (default, failure with { Message = GatewayMessages.ApprovalCancelledAfterPreview })
                : (default, failure);
        }

        return decision switch
        {
            ApprovalDecision.Denied => (default, new Denial(
                RequestOutcome.Denied, BlockReason.ApprovalDenied, GatewayMessages.ApprovalDeniedAfterPreview(profile.Name))),
            ApprovalDecision.Expired => (default, new Denial(
                RequestOutcome.Denied, BlockReason.ApprovalExpired, GatewayMessages.ApprovalExpiredAfterPreview(profile.Name))),
            _ => (WithoutSamples(result), null),
        };
    }

    /// <summary>
    /// The sample of a one-statement preview, with the connection's column and content masking applied to the rows
    /// before and after; null when there is none or it holds no row.
    /// </summary>
    private static PreviewSample? MaskedSample(ConnectionProfile profile, ExecutionResult executed)
    {
        if (executed.Statements is not [{ Sample: { } sample }] || (sample.Before.Count == 0 && sample.After.Count == 0))
        {
            return null;
        }

        var rules = profile.Rules;
        return sample with { Before = Mask(sample.Before), After = Mask(sample.After) };

        IReadOnlyList<object?[]> Mask(IReadOnlyList<object?[]> rows) =>
            ColumnMasker.Apply(
                new QueryResult { Columns = sample.Columns, Rows = rows },
                rules.MaskedColumnPatterns,
                rules.MaskedValueKinds).Rows;
    }

    /// <summary>The result as the AI gets it: the sample was for the person approving only.</summary>
    private static ExecutionResult? WithoutSamples(ExecutionResult? result) =>
        result is null || result.Statements.All(statement => statement.Sample is null)
            ? result
            : result with
            {
                Statements = result.Statements
                    .Select(statement => statement with { Sample = null })
                    .ToArray(),
            };

    /// <summary>
    /// Asks the provider for the plan of one statement, with the same timeout and cancellation as a query. Plans
    /// are only made for plain reads, so always as the main user.
    /// </summary>
    private Task<(QueryResult? Value, Denial? Failure)> ExplainAsync(
        RequestTrace trace,
        ConnectionProfile profile,
        SqlStatement statement,
        CancellationToken callerToken) =>
        RunProviderAsync(
            trace,
            profile,
            ConnectionCredentials.ForReads(profile),
            callerToken,
            (provider, target, password, token, _) =>
                provider.ExplainAsync(target, password, statement, profile.Rules.TimeoutSeconds, token));

    private Task<(T? Value, Denial? Failure)> RunProviderAsync<T>(
        RequestTrace trace,
        ConnectionProfile profile,
        ConnectionProfile target,
        CancellationToken callerToken,
        Func<IDatabaseProvider, ConnectionProfile, string?, CancellationToken, StatementDeadline, Task<T>> call)
        => RunProviderAsync(trace, profile, target, callerToken, Guid.NewGuid(), call);

    /// <summary>
    /// Calls the provider as <paramref name="target"/> (the profile with the credentials chosen for the request),
    /// whose password is decrypted only now. Rules, name, activity and the last-used time come from <paramref name="profile"/>.
    /// <paramref name="runningId"/> is the id shown in "Em uso" (known in advance by the write preview).
    /// </summary>
    private async Task<(T? Value, Denial? Failure)> RunProviderAsync<T>(
        RequestTrace trace,
        ConnectionProfile profile,
        ConnectionProfile target,
        CancellationToken callerToken,
        Guid runningId,
        Func<IDatabaseProvider, ConnectionProfile, string?, CancellationToken, StatementDeadline, Task<T>> call)
    {
        var rules = profile.Rules;
        var password = DecryptPassword(target);

        // queryCts is what the provider sees: it is cancelled by the caller, by the "Em uso" screen and by the
        // statement deadline. The deadline is kept apart so that a timeout can be told apart from a cancellation
        // by the user, and so that a write preview can suspend it while the user decides.
        using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        using var deadline = new StatementDeadline(
            _clock, TimeSpan.FromSeconds(rules.TimeoutSeconds + CancelGraceSeconds), queryCts);

        var running = new RunningQuery
        {
            Id = runningId,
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
            var result = await call(provider, target, password, queryCts.Token, deadline).ConfigureAwait(false);
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            if (!callerToken.IsCancellationRequested && deadline.TimedOut)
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
