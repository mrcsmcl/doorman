namespace Doorman.Gateway;

using System.Data.Common;
using Doorman.Core;
using Microsoft.Extensions.Logging;

/// <summary>
/// Manual transactions (phase 4.3). There is at most one, for the whole Console (which has one connection picker and runs
/// one thing at a time): a second one could wait forever for the locks of the first. In manual mode, reads before any write
/// run as in the automatic mode (main user, read-only, nothing left open). The first write opens the transaction, as the write
/// user when the connection has one. From then on everything on that connection, reads included, runs inside it as that
/// user, so what is pending is seen, until a commit, a rollback, or its loss. Each run is undone alone when it fails or is
/// cancelled. Leaving (<see cref="LeaveAsync"/>) asks first; no answer means rollback. Whatever ends it goes to the
/// history (<see cref="CommitTool"/>, <see cref="RollbackTool"/>) and to <see cref="TransactionEnded"/>.
/// </summary>
public sealed partial class ConsoleService : IAsyncDisposable
{
    /// <summary>History tool name of the commit of a manual transaction.</summary>
    public const string CommitTool = "console_commit";

    /// <summary>History tool name of the rollback (or loss) of a manual transaction.</summary>
    public const string RollbackTool = "console_rollback";

    /// <summary>A transaction open for this long is reported as long (it may be holding locks others wait for).</summary>
    public static readonly TimeSpan LongTransactionAfter = TimeSpan.FromMinutes(5);

    /// <summary>Time to answer when the vault is about to lock; then it is rolled back.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Longest a forced rollback is waited for; it goes on in the background after that.</summary>
    private static readonly TimeSpan ForcedEndLimit = TimeSpan.FromSeconds(15);

    /// <summary>Longest a catalog read beside an open transaction waits (it may be blocked by it).</summary>
    private const int CatalogTimeoutSeconds = 10;

    /// <summary>Held by whoever uses the open transaction: a run, a commit or a rollback.</summary>
    private readonly SemaphoreSlim _transactionGate = new(1, 1);
    private readonly Lock _leavingSync = new();
    private readonly IConsoleTransactionPrompt? _prompt;
    private Leaving? _leaving;
    private volatile OpenTransaction? _open;

    /// <summary>Cancels the run that is using, or opening, the transaction.</summary>
    private volatile CancellationTokenSource? _transactionRun;

    /// <summary>The transaction opened, became long or ended. Raised on any thread.</summary>
    public event EventHandler? TransactionChanged;

    /// <summary>Something that ran, and is committed, changed (or may have changed) the tables of a connection. Raised on any thread.</summary>
    public event EventHandler<ConsoleStructureChange>? StructureChanged;

    /// <summary>The transaction ended, for whatever cause. Raised on any thread, after <see cref="Transaction"/> became null.</summary>
    public event EventHandler<ConsoleTransactionEnd>? TransactionEnded;

    /// <summary>The open manual transaction; null when there is none.</summary>
    public ConsoleTransactionInfo? Transaction => _open?.Info;

    /// <summary>How long the open transaction has been open; zero when there is none.</summary>
    public TimeSpan TransactionAge => _open is { } open ? _clock.GetUtcNow() - open.Info.OpenedAt : TimeSpan.Zero;

    /// <summary>True while there is a transaction to resolve, or a run that is opening one.</summary>
    private bool HasTransaction => _open is not null || _transactionRun is not null;

    /// <summary>The Commit button. No second question, not even in production: each write was confirmed before it ran.</summary>
    public Task CommitAsync() => EndAsync(commit: true, ConsoleTransactionCause.Owner);

    /// <summary>The Rollback button.</summary>
    public Task RollbackAsync() => EndAsync(commit: false, ConsoleTransactionCause.Owner);

    /// <summary>
    /// Called before something that cannot keep the transaction open. True when it may go on: there was none, or it was
    /// committed or rolled back as the owner chose. False when the owner cancelled, or the commit chosen failed and there is
    /// still something to stay for. The vault locks do not wait forever: without an answer in <see cref="AnswerTimeout"/> the
    /// transaction is rolled back, even when an earlier question is the one unanswered.
    /// </summary>
    public async Task<bool> LeaveAsync(ConsoleTransactionCause cause)
    {
        while (HasTransaction)
        {
            Leaving current;
            var mine = false;
            lock (_leavingSync)
            {
                if (_leaving is null)
                {
                    _leaving = new Leaving();
                    mine = true;
                }

                current = _leaving;
            }

            if (mine)
            {
                try
                {
                    return await AskAndEndAsync(cause, current.Expire.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_leavingSync)
                    {
                        _leaving = null;
                    }

                    current.Done.SetResult();
                }
            }

            if (CanCancel(cause))
            {
                // Already being asked.
                return false;
            }

            try
            {
                await current.Done.Task.WaitAsync(AnswerTimeout, _clock).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                current.Expire.Cancel();
                await current.Done.Task.ConfigureAwait(false);
            }
        }

        return true;
    }

    /// <summary>Rolls back without asking (the Console page is gone). Waits a limited time; never throws.</summary>
    public Task AbandonTransactionAsync(ConsoleTransactionCause cause) => ForceRollbackAsync(cause);

    /// <summary>Rolls back what is open. The connection closing with the process has the same effect.</summary>
    public async ValueTask DisposeAsync()
    {
        _vault.StateChanged -= OnVaultStateChanged;
        await ForceRollbackAsync(ConsoleTransactionCause.AppClose).ConfigureAwait(false);
    }

    private static bool CanCancel(ConsoleTransactionCause cause) =>
        cause is not (ConsoleTransactionCause.AutomaticVaultLock or ConsoleTransactionCause.AppUpdate);

    private static TimeSpan? AnswerLimit(ConsoleTransactionCause cause) =>
        cause is ConsoleTransactionCause.VaultLock or ConsoleTransactionCause.AutomaticVaultLock or ConsoleTransactionCause.AppUpdate
            ? AnswerTimeout
            : null;

    private async Task<bool> AskAndEndAsync(ConsoleTransactionCause cause, CancellationToken expired)
    {
        var canCancel = CanCancel(cause);
        var answer = ConsoleTransactionAnswer.None;
        if (_prompt is not null && Transaction is { } info)
        {
            var limit = AnswerLimit(cause);
            using var timeout = new CancellationTokenSource(limit ?? Timeout.InfiniteTimeSpan, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, expired);
            try
            {
                answer = await _prompt.AskAsync(new ConsoleTransactionQuestion(info, cause, canCancel, limit), linked.Token)
                    .WaitAsync(linked.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Question about the Console transaction failed ({ExceptionType}).", ex.GetType().Name);
                }

                answer = ConsoleTransactionAnswer.None;
            }
        }

        switch (answer)
        {
            case ConsoleTransactionAnswer.Cancel when canCancel:
                return false;

            case ConsoleTransactionAnswer.Commit:
                var commit = EndAsync(commit: true, cause);
                if (AnswerLimit(cause) is not null)
                {
                    // Neither a long run nor a dead network may hold the lock: the commit then goes on by itself.
                    try
                    {
                        await commit.WaitAsync(ForcedEndLimit, _clock).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        _logger.LogWarning("The commit of the Console transaction is taking long.");
                        CancelTransactionRun();
                        return true;
                    }
                }

                // A commit that failed is worth staying for, when staying is possible: the owner sees what happened.
                var outcome = await commit.ConfigureAwait(false);
                return !canCancel || outcome is null or ConsoleTransactionOutcome.Committed;

            default:
                await ForceRollbackAsync(cause).ConfigureAwait(false);
                return true;
        }
    }

    /// <summary>Cancels the run using the transaction and rolls back, waiting for at most <see cref="ForcedEndLimit"/>.</summary>
    private async Task ForceRollbackAsync(ConsoleTransactionCause cause)
    {
        if (!HasTransaction)
        {
            return;
        }

        try
        {
            CancelTransactionRun();
            await EndAsync(commit: false, cause).WaitAsync(ForcedEndLimit, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // It goes on by itself; nothing can be committed any more.
            _logger.LogWarning("The rollback of the Console transaction is taking long.");
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} rolling back the Console transaction.", ex.GetType().FullName);
        }
    }

    private void CancelTransactionRun()
    {
        try
        {
            _transactionRun?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run just ended.
        }
    }

    /// <summary>Ends the open transaction after the run using it. Null when there was none (any more). Recorded in the history.</summary>
    private async Task<ConsoleTransactionOutcome?> EndAsync(bool commit, ConsoleTransactionCause cause)
    {
        await _transactionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return _open is { } open ? await EndOpenAsync(open, commit, cause).ConfigureAwait(false) : null;
        }
        finally
        {
            _transactionGate.Release();
        }
    }

    /// <summary>As <see cref="EndAsync"/>, for a caller that holds the gate.</summary>
    private async Task<ConsoleTransactionOutcome> EndOpenAsync(OpenTransaction open, bool commit, ConsoleTransactionCause cause)
    {
        var trace = NewTrace(commit ? CommitTool : RollbackTool);
        trace.UseConnection(open.Profile);
        var outcome = ConsoleTransactionOutcome.RolledBack;
        string? message = null;
        if (commit)
        {
            try
            {
                await open.Session.CommitAsync().ConfigureAwait(false);
                outcome = ConsoleTransactionOutcome.Committed;
            }
            catch (Exception ex) when (ex is CommitOutcomeUnknownException or DatabaseTransactionEndedException)
            {
                outcome = ConsoleTransactionOutcome.Unknown;
            }
            catch (Exception ex)
            {
                outcome = ConsoleTransactionOutcome.CommitRefused;
                message = ex is DbException ? ex.Message : null;
                _logger.LogWarning("Console commit failed ({ExceptionType}).", ex.GetType().Name);
            }
        }
        else
        {
            await open.Session.RollbackAsync().ConfigureAwait(false);
        }

        Finish(open, trace, new ConsoleTransactionEnd(open.Info, outcome, cause, message));
        if (open.StructureChanged && outcome != ConsoleTransactionOutcome.RolledBack)
        {
            RaiseStructureChanged(open.Info.ConnectionId, isCertain: true);
        }

        return outcome;
    }

    /// <summary>Forgets a transaction that is over, records it and tells the page. The caller holds the gate.</summary>
    private void Finish(OpenTransaction open, RequestTrace trace, ConsoleTransactionEnd end)
    {
        Forget(open);
        var ok = end.Outcome is ConsoleTransactionOutcome.Committed or ConsoleTransactionOutcome.RolledBack;
        trace.Complete(
            ok ? RequestOutcome.Executed : RequestOutcome.Failed,
            ok ? null : BlockReason.DatabaseError,
            end.Outcome == ConsoleTransactionOutcome.Unknown ? "Outcome unknown (" + end.Cause + ")" : end.Cause.ToString(),
            end.Detail);
        Raise(() => TransactionEnded?.Invoke(this, end));
    }

    private void Forget(OpenTransaction open)
    {
        open.Timer?.Dispose();
        _open = null;
        Raise(() => TransactionChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>After a run that is already committed: DDL for certain, code perhaps.</summary>
    private void NoteStructure(Guid connectionId, IReadOnlyList<SqlStatement> statements)
    {
        if (statements.Any(statement => statement.Kind == StatementKind.Ddl || statement.IsSelectInto))
        {
            RaiseStructureChanged(connectionId, isCertain: true);
        }
        else if (statements.Any(statement => statement.Kind is StatementKind.ProceduralBlock or StatementKind.Execute))
        {
            RaiseStructureChanged(connectionId, isCertain: false);
        }
    }

    private void RaiseStructureChanged(Guid connectionId, bool isCertain) =>
        Raise(() => StructureChanged?.Invoke(this, new ConsoleStructureChange(connectionId, isCertain)));

    private void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} in a listener of the Console transaction.", ex.GetType().FullName);
        }
    }

    /// <summary>The safety net: whatever locks (or erases) the vault without asking first still leaves nothing open.</summary>
    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        if (_vault.State != VaultState.Unlocked && HasTransaction)
        {
            _ = Task.Run(() => ForceRollbackAsync(ConsoleTransactionCause.VaultLock));
        }
    }

    private void OnLongTransaction(object? state)
    {
        if (_open is { } open && ReferenceEquals(open, state))
        {
            open.Info = open.Info with { IsLong = true };
            Raise(() => TransactionChanged?.Invoke(this, EventArgs.Empty));
        }
    }

    /// <summary>
    /// Where a run goes, decided before anything is asked: the open transaction, a new one, or (null) by itself as in the
    /// automatic mode. <see cref="ConsoleTransactionNote"/> other than None: it cannot run.
    /// </summary>
    private (TransactionRoute? Route, ConsoleTransactionNote Refusal) RouteFor(ConnectionProfile profile, bool manual, bool readOnly)
    {
        var open = _open;
        if (open is not null && open.Info.ConnectionId == profile.Id)
        {
            return (new TransactionRoute(open), ConsoleTransactionNote.None);
        }

        if (!manual || readOnly)
        {
            return (null, ConsoleTransactionNote.None);
        }

        if (open is not null)
        {
            return (null, ConsoleTransactionNote.OtherConnection);
        }

        return _providers.Get(profile.Kind) is ITransactionalDatabaseProvider
            ? (new TransactionRoute(null), ConsoleTransactionNote.None)
            : (null, ConsoleTransactionNote.Unsupported);
    }

    /// <summary>True when <paramref name="statements"/> would commit the transaction by themselves on this engine.</summary>
    private bool CommitsByItself(ConnectionProfile profile, IReadOnlyList<SqlStatement> statements) =>
        _providers.Get(profile.Kind) is ITransactionalDatabaseProvider { DdlCommits: true }
        && statements.Any(statement => statement.Kind == StatementKind.Ddl);

    /// <summary>The owner agrees to commit <paramref name="pending"/> so that DDL can run, and it was committed.</summary>
    private async Task<bool> CommitForDdlAsync(OpenTransaction pending, CancellationToken cancellationToken)
    {
        if (_prompt is null || !await _prompt.ConfirmDdlCommitAsync(pending.Info, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await _transactionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Rolled back while the owner was deciding (the vault locked): not what the owner agreed to.
            return ReferenceEquals(_open, pending)
                && await EndOpenAsync(pending, commit: true, ConsoleTransactionCause.Ddl).ConfigureAwait(false) == ConsoleTransactionOutcome.Committed;
        }
        finally
        {
            _transactionGate.Release();
        }
    }

    /// <summary>
    /// Runs the request inside the manual transaction, opening it when the route says so. When the run that opened it fails,
    /// nothing is pending and it is closed again, without a word, unless the database had already ended it: code that committed
    /// before failing left something behind. Holds the gate all along.
    /// </summary>
    private async Task<TransactionRunResult> RunInTransactionAsync(
        ConnectionProfile profile,
        TransactionRoute route,
        ExecutionRequest request,
        Func<ExecutionResult, bool>? accept,
        CancellationToken callerToken)
    {
        await _transactionGate.WaitAsync(callerToken).ConfigureAwait(false);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        _transactionRun = run;
        try
        {
            // The owner may have taken long to confirm: the vault or the transaction may be gone by now.
            if (_vault.State != VaultState.Unlocked)
            {
                return new TransactionRunResult { Failure = new Denial(RequestOutcome.Blocked, BlockReason.VaultLocked, GatewayMessages.Unexpected) };
            }

            if (!ReferenceEquals(route.Joined, _open))
            {
                return new TransactionRunResult
                {
                    Failure = new Denial(RequestOutcome.Cancelled, BlockReason.CancelledByUser, GatewayMessages.Cancelled),
                    Note = ConsoleTransactionNote.Ended,
                };
            }

            var open = route.Joined;
            if (open is null)
            {
                var target = ConnectionCredentials.ForWrites(profile);
                var (session, openFailure, _) = await RunAsync(
                    profile,
                    target,
                    request.TimeoutSeconds,
                    (provider, credentials, password, token) =>
                        ((ITransactionalDatabaseProvider)provider).BeginTransactionAsync(credentials, password, token),
                    run.Token).ConfigureAwait(false);
                if (session is null)
                {
                    return new TransactionRunResult { Failure = openFailure };
                }

                open = Remember(profile, session);
            }

            var opened = route.Joined is null;
            DatabaseTransactionRun? done;
            Denial? failure;
            ErrorPlace place;
            try
            {
                (done, failure, place) = await GuardAsync(
                    profile,
                    request.TimeoutSeconds,
                    token => ExecuteInAsync(open, request, accept, token),
                    run.Token).ConfigureAwait(false);
            }
            catch (Exception) when (opened)
            {
                await open.Session.RollbackAsync().ConfigureAwait(false);
                Forget(open);
                throw;
            }

            if (done is null || !done.Accepted)
            {
                if (opened && open.Session.IsOpen)
                {
                    await open.Session.RollbackAsync().ConfigureAwait(false);
                    Forget(open);
                    return new TransactionRunResult { Run = done, Failure = failure, Place = place };
                }
            }
            else if (request.Statements.Any(statement => statement.Kind == StatementKind.Ddl || statement.IsSelectInto))
            {
                open.StructureChanged = true;
            }

            var note = opened ? ConsoleTransactionNote.Opened : ConsoleTransactionNote.None;
            if (!open.Session.IsOpen)
            {
                note = ConsoleTransactionNote.Ended;
                var trace = NewTrace(RollbackTool);
                trace.UseConnection(open.Profile);
                Finish(open, trace, new ConsoleTransactionEnd(open.Info, ConsoleTransactionOutcome.Unknown, ConsoleTransactionCause.Database));
            }
            else if (open.Session.WasRestarted)
            {
                note = ConsoleTransactionNote.Restarted;
            }

            return new TransactionRunResult { Run = done, Failure = failure, Place = place, Note = note };
        }
        finally
        {
            _transactionRun = null;
            _transactionGate.Release();
        }
    }

    /// <summary>One run in the session; its way of saying "it is over" becomes a plain failure (the caller reads IsOpen).</summary>
    private static async Task<DatabaseTransactionRun> ExecuteInAsync(
        OpenTransaction open, ExecutionRequest request, Func<ExecutionResult, bool>? accept, CancellationToken token)
    {
        try
        {
            return await open.Session.ExecuteAsync(request, accept, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!open.Session.IsOpen && ex is not (DbException or OperationCanceledException))
        {
            // The driver's or the session's "no transaction any more".
            throw new TransactionLostException(ex);
        }
    }

    private OpenTransaction Remember(ConnectionProfile profile, IDatabaseTransaction session)
    {
        var open = new OpenTransaction(session, profile)
        {
            Info = new ConsoleTransactionInfo
            {
                ConnectionId = profile.Id,
                ConnectionName = profile.Name,
                OpenedAt = _clock.GetUtcNow(),
                UsesWriteUser = ConnectionCredentials.HasWriteUser(profile),
            },
        };
        _open = open;
        open.Timer = _clock.CreateTimer(OnLongTransaction, open, LongTransactionAfter, Timeout.InfiniteTimeSpan);
        Raise(() => TransactionChanged?.Invoke(this, EventArgs.Empty));
        return open;
    }

    /// <summary>True when the open transaction changed the structure of this connection's database: a read of the catalog would wait.</summary>
    internal bool StructureChangedIn(Guid connectionId) =>
        _open is { StructureChanged: true } open && open.Info.ConnectionId == connectionId;

    /// <summary>Everything run on the connection now, reads included, goes in a transaction of the write user.</summary>
    internal bool RunsAsWriteUser(Guid connectionId) =>
        _open is { Info.UsesWriteUser: true } open && open.Info.ConnectionId == connectionId;

    /// <summary>Seconds a catalog read by another connection may take, less when the open transaction may be blocking it.</summary>
    internal int CatalogTimeout(Guid connectionId, int timeoutSeconds) =>
        _open is { } open && open.Info.ConnectionId == connectionId ? Math.Min(timeoutSeconds, CatalogTimeoutSeconds) : timeoutSeconds;

    /// <summary>The transaction and the profile it was opened with (its credentials stay the same until it ends).</summary>
    private sealed class OpenTransaction(IDatabaseTransaction session, ConnectionProfile profile)
    {
        public IDatabaseTransaction Session { get; } = session;

        public ConnectionProfile Profile { get; } = profile;

        public required ConsoleTransactionInfo Info { get; set; }

        public ITimer? Timer { get; set; }

        /// <summary>DDL is pending in it.</summary>
        public bool StructureChanged { get; set; }
    }

    /// <param name="Joined">The open transaction to run in; null: open one.</param>
    private sealed record TransactionRoute(OpenTransaction? Joined);

    /// <summary>What happened to a run in the transaction. <see cref="Run"/> is null when it failed.</summary>
    private sealed record TransactionRunResult
    {
        public DatabaseTransactionRun? Run { get; init; }

        public Denial? Failure { get; init; }

        public ErrorPlace Place { get; init; }

        public ConsoleTransactionNote Note { get; init; }
    }

    /// <summary>A question being answered; a vault lock that cannot wait for it any longer cancels it.</summary>
    private sealed class Leaving
    {
        public CancellationTokenSource Expire { get; } = new();

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The run found the transaction over. Not a database message: nothing to show but the end itself.</summary>
    private sealed class TransactionLostException(Exception inner) : DbException("", inner);
}
