using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Doorman.Core;

namespace Doorman.Mcp.Tests;

/// <summary>Returns canned results and records the <see cref="ClientContext"/> of every call.</summary>
internal sealed class FakeGateway : IQueryGateway
{
    public ConcurrentQueue<ClientContext> Seen { get; } = new();

    public GatewayResult<IReadOnlyList<ConnectionSummary>> Connections { get; set; } =
        GatewayResult<IReadOnlyList<ConnectionSummary>>.Success(
        [
            new ConnectionSummary
            {
                Name = "VENDAS-DEV",
                Kind = DatabaseKind.Oracle,
                Environment = EnvironmentKind.Development,
                Description = "Test database",
                Instructions = "Orders tables start with ORD_.",
                MaxRows = 500,
                AllowedOperations = ["SELECT", "UPDATE"],
                ApprovalRequired = [],
            },
        ]);

    public GatewayResult<IReadOnlyList<TableInfo>> Tables { get; set; } =
        GatewayResult<IReadOnlyList<TableInfo>>.Success([new TableInfo("APP", "CLIENTE", "TABLE", null)]);

    public GatewayResult<TableDescription> Table { get; set; } =
        GatewayResult<TableDescription>.Success(new TableDescription
        {
            Schema = "APP",
            Name = "CLIENTE",
            Type = "TABLE",
            Columns = [new ColumnDescription { Name = "ID", DataType = "NUMBER", IsNullable = false, Precision = 10, Scale = 0 }],
            PrimaryKey = ["ID"],
        });

    public GatewayResult<QueryResult> Query { get; set; } =
        GatewayResult<QueryResult>.Success(new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER")],
            Rows = [new object?[] { 1L }],
        });

    public GatewayResult<ExecutionResult> Execution { get; set; } =
        GatewayResult<ExecutionResult>.Success(new ExecutionResult
        {
            Committed = true,
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 1, ElapsedMs = 3 }],
        });

    public Task<GatewayResult<IReadOnlyList<ConnectionSummary>>> ListConnectionsAsync(
        ClientContext client, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Connections);
    }

    public Task<GatewayResult<IReadOnlyList<TableInfo>>> ListTablesAsync(
        ClientContext client, string connection, string? schema, string? nameFilter, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Tables);
    }

    public GatewayResult<IReadOnlyList<ColumnMatch>> Columns { get; set; } =
        GatewayResult<IReadOnlyList<ColumnMatch>>.Success([new ColumnMatch("APP", "CLIENTE", "CPF", "VARCHAR2(11)")]);

    public GatewayResult<ObjectSource> Source { get; set; } =
        GatewayResult<ObjectSource>.Success(new ObjectSource
        {
            Schema = "APP",
            Name = "V_CLIENTE",
            Type = "VIEW",
            Lines = ["SELECT 1", "FROM DUAL"],
            TotalLines = 5,
        });

    public List<(string Pattern, string? Schema)> ColumnCalls { get; } = [];

    public List<(string Object, int StartLine, int MaxLines)> SourceCalls { get; } = [];

    public Task<GatewayResult<IReadOnlyList<ColumnMatch>>> FindColumnsAsync(
        ClientContext client, string connection, string pattern, string? schema, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        ColumnCalls.Add((pattern, schema));
        return Task.FromResult(Columns);
    }

    public Task<GatewayResult<ObjectSource>> GetSourceAsync(
        ClientContext client, string connection, string objectName, int startLine, int maxLines,
        CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        SourceCalls.Add((objectName, startLine, maxLines));
        return Task.FromResult(Source);
    }

    public GatewayResult<IReadOnlyList<SavedQuerySummary>> SavedQueries { get; set; } =
        GatewayResult<IReadOnlyList<SavedQuerySummary>>.Success(
        [
            new SavedQuerySummary(
                "PEDIDOS_DO_CLIENTE",
                "Pedidos de um cliente",
                "VENDAS-DEV",
                [new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Number, DefaultValue = null }]),
        ]);

    public List<string?> SavedQueryListCalls { get; } = [];

    public List<(string Name, IReadOnlyDictionary<string, object?> Parameters)> SavedQueryRuns { get; } = [];

    public Task<GatewayResult<IReadOnlyList<SavedQuerySummary>>> ListSavedQueriesAsync(
        ClientContext client, string? connection, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        SavedQueryListCalls.Add(connection);
        return Task.FromResult(SavedQueries);
    }

    public Task<GatewayResult<ExecutionResult>> RunSavedQueryAsync(
        ClientContext client, string name, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        SavedQueryRuns.Add((name, parameters));
        return Task.FromResult(Execution);
    }

    public Task<GatewayResult<TableDescription>> DescribeTableAsync(
        ClientContext client, string connection, string table, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Table);
    }

    public Task<GatewayResult<QueryResult>> RunQueryAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Query);
    }

    public Task<GatewayResult<ExecutionResult>> ExecuteSqlAsync(
        ClientContext client, string connection, string sql, int? maxRows, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Execution);
    }

    public GatewayResult<QueryResult> Plan { get; set; } =
        GatewayResult<QueryResult>.Success(new QueryResult
        {
            Columns = [new ColumnInfo("PLAN", "TEXT")],
            Rows = [new object?[] { "TABLE ACCESS FULL CLIENTE" }],
        });

    public Task<GatewayResult<QueryResult>> ExplainQueryAsync(
        ClientContext client, string connection, string sql, CancellationToken cancellationToken)
    {
        Seen.Enqueue(client);
        return Task.FromResult(Plan);
    }
}

internal sealed class FakeClientRepository : IClientRepository
{
    private readonly object _sync = new();
    private readonly List<AiClient> _clients = [];

    public ConcurrentQueue<Guid> TouchedIds { get; } = new();

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public IReadOnlyList<AiClient> GetAll()
    {
        lock (_sync)
        {
            return _clients.OrderBy(c => c.Name).ToList();
        }
    }

    public AiClient? GetById(Guid id)
    {
        lock (_sync)
        {
            return _clients.FirstOrDefault(c => c.Id == id);
        }
    }

    public AiClient? FindByTokenHash(byte[] tokenHash)
    {
        lock (_sync)
        {
            return _clients.FirstOrDefault(c => c.TokenHash.AsSpan().SequenceEqual(tokenHash));
        }
    }

    public void Save(AiClient client)
    {
        lock (_sync)
        {
            _clients.RemoveAll(c => c.Id == client.Id);
            _clients.Add(client);
        }
    }

    public void Delete(Guid id)
    {
        lock (_sync)
        {
            _clients.RemoveAll(c => c.Id == id);
        }
    }

    public void TouchLastSeen(Guid id, DateTimeOffset when) => TouchedIds.Enqueue(id);
}

internal sealed class FakeTokenService : IClientTokenService
{
    public GeneratedToken Generate()
    {
        var token = "dmn_" + Guid.NewGuid().ToString("N");
        return new GeneratedToken(token, Hash(token), token[..8]);
    }

    public byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}

internal sealed class FakeSettings(AppSettings initial) : ISettingsStore
{
    public AppSettings Current { get; set; } = initial;

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public AppSettings Load() => Current;

    public void Save(AppSettings settings) => Current = settings;
}

internal sealed class FakeActivityMonitor : IActivityMonitor
{
    public ConcurrentQueue<ClientContext> Recorded { get; } = new();

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public IReadOnlyList<RunningQuery> Running => [];

    public IReadOnlyList<ClientSession> Sessions => [];

    public void RecordClientActivity(ClientContext client) => Recorded.Enqueue(client);

    public IDisposable BeginQuery(RunningQuery query, CancellationTokenSource cancellation) => new NoopDisposable();

    public bool Cancel(Guid runningQueryId) => false;

    public void SetState(Guid runningQueryId, RunningQueryState state)
    {
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
