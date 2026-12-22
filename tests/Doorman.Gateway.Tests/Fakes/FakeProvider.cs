namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Records calls and returns configurable results. Honors cancellation tokens.</summary>
internal sealed class FakeProvider : IDatabaseProvider
{
    public DatabaseKind Kind => DatabaseKind.Oracle;

    public List<ExecutionRequest> Requests { get; } = [];

    public List<string?> Passwords { get; } = [];

    /// <summary>Every call that reached the provider: method name, the profile it got and the password it got.</summary>
    public List<(string Method, ConnectionProfile Profile, string? Password)> Calls { get; } = [];

    public List<(string? Schema, string? NameFilter, int MaxResults)> ListCalls { get; } = [];

    public List<string> DescribeCalls { get; } = [];

    /// <summary>Behaviour of ExecuteAsync. Defaults to <see cref="Result"/>.</summary>
    public Func<ExecutionRequest, CancellationToken, Task<ExecutionResult>>? OnExecute { get; set; }

    public ExecutionResult Result { get; set; } = new();

    public IReadOnlyList<TableInfo> Tables { get; set; } = [];

    /// <summary>Null means "not found".</summary>
    public TableDescription? Description { get; set; }

    public string BuildConnectionString(ConnectionProfile profile, string? password) => throw new NotSupportedException();

    public Task<string> TestConnectionAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<PrivilegeReport> CheckPrivilegesAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(
        ConnectionProfile profile, string? password, string? schema, string? nameFilter, int maxResults,
        CancellationToken cancellationToken)
    {
        ListCalls.Add((schema, nameFilter, maxResults));
        Calls.Add((nameof(ListTablesAsync), profile, password));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Tables);
    }

    public Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        DescribeCalls.Add(table);
        Calls.Add((nameof(DescribeTableAsync), profile, password));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Description);
    }

    public async Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            // The Console catalog reads on more than one connection at once.
            Requests.Add(request);
            Passwords.Add(password);
            Calls.Add((nameof(ExecuteAsync), profile, password));
        }

        if (OnExecute is not null)
        {
            return await OnExecute(request, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Result;
    }

    public List<(string Pattern, string? Schema, int Limit)> FindColumnsCalls { get; } = [];

    public IReadOnlyList<ColumnMatch> Columns { get; set; } = [];

    public Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken)
    {
        FindColumnsCalls.Add((pattern, schema, limit));
        Calls.Add((nameof(FindColumnsAsync), profile, password));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Columns);
    }

    public List<string> GetSourceCalls { get; } = [];

    /// <summary>Null means "not found".</summary>
    public ObjectSource? Source { get; set; }

    public Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken)
    {
        GetSourceCalls.Add(objectName);
        Calls.Add((nameof(GetSourceAsync), profile, password));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Source);
    }

    /// <summary>Statement text and timeout of every estimate asked.</summary>
    public List<(string Text, int TimeoutSeconds)> EstimateCalls { get; } = [];

    /// <summary>Behaviour of EstimateRowsAsync. Unset: not supported, like a provider without estimates.</summary>
    public Func<SqlStatement, CancellationToken, Task<long?>>? OnEstimate { get; set; }

    public Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        EstimateCalls.Add((statement.Text, timeoutSeconds));
        Calls.Add((nameof(EstimateRowsAsync), profile, password));
        return OnEstimate is null ? throw new NotSupportedException() : OnEstimate(statement, cancellationToken);
    }

    public List<string> ExplainCalls { get; } = [];

    public QueryResult Plan { get; set; } = new() { Columns = [new ColumnInfo("PLAN", "TEXT")], Rows = [] };

    public Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        ExplainCalls.Add(statement.Text);
        Passwords.Add(password);
        Calls.Add((nameof(ExplainAsync), profile, password));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Plan);
    }

    /// <summary>Decision returned by the last confirm call; null when confirm was never called.</summary>
    public bool? LastConfirmation { get; private set; }

    /// <summary>Token the provider received in the last ExecuteWithConfirmationAsync call.</summary>
    public CancellationToken LastToken { get; private set; }

    public async Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        LastToken = cancellationToken;
        Calls.Add((nameof(ExecuteWithConfirmationAsync), profile, password));
        var result = await ExecuteAsync(profile, password, request, cancellationToken).ConfigureAwait(false);
        LastConfirmation = await confirm(result, cancellationToken).ConfigureAwait(false);
        return result with { Committed = LastConfirmation.Value };
    }
}
