namespace Doorman.Gateway.Tests.Fakes;

using System.Data.Common;
using Doorman.Core;

/// <summary>A database error as a driver would throw it.</summary>
internal sealed class FakeDbException(string message) : DbException(message);

/// <summary>A <see cref="FakeProvider"/> that also keeps transactions open (the Console's manual mode).</summary>
internal sealed class FakeTransactionalProvider(FakeProvider plain) : IDatabaseProvider, ITransactionalDatabaseProvider
{
    public bool DdlCommits { get; set; }

    /// <summary>Every transaction opened: the credentials it got and what was done with it.</summary>
    public List<FakeTransaction> Opened { get; } = [];

    /// <summary>Behaviour of every request run in a transaction. Null: succeeds, one row affected per statement.</summary>
    public Func<FakeTransaction, ExecutionRequest, CancellationToken, Task<ExecutionResult>>? OnRun { get; set; }

    public DatabaseKind Kind => plain.Kind;

    public Task<IDatabaseTransaction> BeginTransactionAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = new FakeTransaction(this, profile, password);
        Opened.Add(transaction);
        return Task.FromResult<IDatabaseTransaction>(transaction);
    }

    public string BuildConnectionString(ConnectionProfile profile, string? password) => plain.BuildConnectionString(profile, password);

    public Task<string> TestConnectionAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        plain.TestConnectionAsync(profile, password, cancellationToken);

    public Task<PrivilegeReport> CheckPrivilegesAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        plain.CheckPrivilegesAsync(profile, password, cancellationToken);

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(
        ConnectionProfile profile, string? password, string? schema, string? nameFilter, int maxResults, CancellationToken cancellationToken) =>
        plain.ListTablesAsync(profile, password, schema, nameFilter, maxResults, cancellationToken);

    public Task<TableDescription?> DescribeTableAsync(ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken) =>
        plain.DescribeTableAsync(profile, password, table, cancellationToken);

    public Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken) =>
        plain.ExecuteAsync(profile, password, request, cancellationToken);

    public Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds, CancellationToken cancellationToken) =>
        plain.ExplainAsync(profile, password, statement, timeoutSeconds, cancellationToken);

    public Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken) =>
        plain.ExecuteWithConfirmationAsync(profile, password, request, confirm, cancellationToken);

    public Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit, CancellationToken cancellationToken) =>
        plain.FindColumnsAsync(profile, password, pattern, schema, limit, cancellationToken);

    public Task<ObjectSource?> GetSourceAsync(ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken) =>
        plain.GetSourceAsync(profile, password, objectName, cancellationToken);

    public Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds, CancellationToken cancellationToken) =>
        plain.EstimateRowsAsync(profile, password, statement, timeoutSeconds, cancellationToken);
}

/// <summary>Records what runs in it, what stayed pending and how it ended.</summary>
internal sealed class FakeTransaction(FakeTransactionalProvider provider, ConnectionProfile profile, string? password) : IDatabaseTransaction
{
    public ConnectionProfile Profile { get; } = profile;

    public string? Password { get; } = password;

    public List<ExecutionRequest> Requests { get; } = [];

    /// <summary>SQL of the requests that were not undone.</summary>
    public List<string> Pending { get; } = [];

    public bool Committed { get; private set; }

    public bool RolledBack { get; private set; }

    /// <summary>Thrown by the commit.</summary>
    public Exception? CommitError { get; set; }

    public bool IsOpen { get; private set; } = true;

    public bool WasRestarted { get; set; }

    /// <summary>The database ended it, or the connection was lost.</summary>
    public void Lose() => IsOpen = false;

    public async Task<DatabaseTransactionRun> ExecuteAsync(
        ExecutionRequest request, Func<ExecutionResult, bool>? accept, CancellationToken cancellationToken)
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("Not open.");
        }

        Requests.Add(request);
        var result = provider.OnRun is { } run
            ? await run(this, request, cancellationToken)
            : new ExecutionResult
            {
                Statements = request.Statements.Select((statement, index) => new StatementResult { Index = index, Kind = statement.Kind, AffectedRows = 1 }).ToArray(),
            };
        if (!IsOpen)
        {
            return new DatabaseTransactionRun(result, accept is null);
        }

        if (accept is not null && !accept(result))
        {
            return new DatabaseTransactionRun(result, false);
        }

        Pending.AddRange(request.Statements.Select(statement => statement.Text));
        return new DatabaseTransactionRun(result, true);
    }

    /// <summary>The commit waits for this.</summary>
    public Task CommitGate { get; set; } = Task.CompletedTask;

    public async Task CommitAsync()
    {
        Assert.True(IsOpen);
        await CommitGate;
        IsOpen = false;
        if (CommitError is not null)
        {
            throw CommitError;
        }

        Committed = true;
    }

    public Task RollbackAsync()
    {
        RolledBack |= IsOpen;
        IsOpen = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(RollbackAsync());
}

/// <summary>Answers the questions about the open transaction, or leaves them unanswered.</summary>
internal sealed class FakeTransactionPrompt : IConsoleTransactionPrompt
{
    /// <summary>Null: never answers.</summary>
    public ConsoleTransactionAnswer? Answer { get; set; } = ConsoleTransactionAnswer.Commit;

    public bool DdlAnswer { get; set; } = true;

    public List<ConsoleTransactionQuestion> Asked { get; } = [];

    public int DdlAsked { get; private set; }

    public Task<ConsoleTransactionAnswer> AskAsync(ConsoleTransactionQuestion question, CancellationToken cancellationToken)
    {
        Asked.Add(question);
        return Answer is { } answer ? Task.FromResult(answer) : new TaskCompletionSource<ConsoleTransactionAnswer>().Task;
    }

    public Task<bool> ConfirmDdlCommitAsync(ConsoleTransactionInfo transaction, CancellationToken cancellationToken)
    {
        DdlAsked++;
        return Task.FromResult(DdlAnswer);
    }
}
