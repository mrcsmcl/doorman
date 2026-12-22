using Doorman.Core;

namespace Doorman.Assistant.Tests;

/// <summary>A database that only describes tables. Anything else would be a mistake of the assistant, so it throws.</summary>
internal sealed class FakeStructure : IDatabaseProvider, IDatabaseProviderFactory
{
    public Dictionary<string, TableDescription> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Asked { get; } = [];

    public Exception? Failure { get; set; }

    public DatabaseKind Kind => DatabaseKind.Oracle;

    public IReadOnlyCollection<DatabaseKind> SupportedKinds => [DatabaseKind.Oracle];

    public IDatabaseProvider Get(DatabaseKind kind) => this;

    public Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Asked.Add(table);
        return Failure is null ? Task.FromResult(Tables.GetValueOrDefault(table)) : throw Failure;
    }

    public string BuildConnectionString(ConnectionProfile profile, string? password) => throw new NotSupportedException();

    public Task<string> TestConnectionAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<PrivilegeReport> CheckPrivilegesAsync(ConnectionProfile profile, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(
        ConnectionProfile profile, string? password, string? schema, string? nameFilter, int maxResults,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<long?> EstimateRowsAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}
