using System.Net.Http.Headers;
using System.Text;
using Doorman.Core;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Doorman.Mcp.Tests;

public sealed class McpEndpointTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task MissingTokenIsRefusedWhenTokensAreRequired()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);

        using var response = await PostAsync(harness.Port);

        Assert.Equal(401, (int)response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    [Fact]
    public async Task MissingTokenIsAcceptedWhenTokensAreOptional()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);

        using var response = await PostAsync(harness.Port);

        Assert.NotEqual(401, (int)response.StatusCode);
        Assert.NotEqual(403, (int)response.StatusCode);
    }

    [Fact]
    public async Task UnknownTokenIsRefused()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);

        using var response = await PostAsync(harness.Port, token: "dmn_unknown");

        Assert.Equal(401, (int)response.StatusCode);
    }

    [Fact]
    public async Task DisabledClientIsRefusedEvenWhenTokensAreOptional()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);
        var (_, token) = harness.AddClient(enabled: false);

        using var response = await PostAsync(harness.Port, token);

        Assert.Equal(401, (int)response.StatusCode);
    }

    [Fact]
    public async Task ForeignOriginIsForbidden()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);
        var (_, token) = harness.AddClient();

        using var response = await PostAsync(harness.Port, token, origin: "http://evil.example");

        Assert.Equal(403, (int)response.StatusCode);
    }

    [Fact]
    public async Task LoopbackOriginIsNotForbidden()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);
        var (_, token) = harness.AddClient();

        using var response = await PostAsync(harness.Port, token, origin: $"http://localhost:{harness.Port}");

        Assert.NotEqual(403, (int)response.StatusCode);
        Assert.NotEqual(401, (int)response.StatusCode);
    }

    [Fact]
    public async Task ToolsAreListedWithAnnotations()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var tools = await mcp.ListToolsAsync(cancellationToken: Ct());

        Assert.Equal(
            new[]
            {
                "describe_table", "execute_sql", "explain_query", "find_columns", "get_source", "list_connections",
                "list_saved_queries", "list_tables", "run_query", "run_saved_query",
            },
            tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        foreach (var name in new[] { "list_connections", "list_tables", "describe_table", "run_query", "explain_query", "find_columns", "get_source", "list_saved_queries" })
        {
            var annotations = tools.Single(t => t.Name == name).ProtocolTool.Annotations;
            Assert.True(annotations?.ReadOnlyHint == true, $"{name} should be read-only");
        }

        foreach (var name in new[] { "execute_sql", "run_saved_query" })
        {
            var write = tools.Single(t => t.Name == name).ProtocolTool.Annotations;
            Assert.True(write?.DestructiveHint == true, $"{name} should be destructive");
            Assert.False(write?.ReadOnlyHint == true);
        }
    }

    [Fact]
    public async Task RunQueryReturnsJsonAndGatewaySeesClientIdentity()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (client, token) = harness.AddClient(allowed: [Guid.NewGuid()]);
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "run_query",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["sql"] = "select 1 from dual" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        Assert.Equal(1, payload["rowCount"]!.GetValue<int>());
        Assert.Equal(1L, payload["rows"]![0]![0]!.GetValue<long>());

        var seen = harness.Gateway.Seen.ToArray().Last(c => c.ClientId == client.Id);
        Assert.Equal(client.Name, seen.Name);
        Assert.Equal("test-agent", seen.AgentName);
        Assert.Equal("9.9.9", seen.AgentVersion);
        Assert.False(string.IsNullOrEmpty(seen.SessionId));
        Assert.Equal(client.AllowedConnectionIds, seen.AllowedConnectionIds);

        Assert.Contains(harness.Activity.Recorded.ToArray(), c => c.ClientId == client.Id);
    }

    [Fact]
    public async Task FindColumnsReturnsMatchesAndPassesArguments()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "find_columns",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["pattern"] = "%CPF%", ["schema"] = "APP" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        Assert.Equal(1, payload["count"]!.GetValue<int>());
        Assert.False(payload["truncated"]!.GetValue<bool>());
        Assert.Equal("CPF", payload["columns"]![0]!["column"]!.GetValue<string>());
        Assert.Equal(("%CPF%", "APP"), harness.Gateway.ColumnCalls.Single());
    }

    [Fact]
    public async Task ListSavedQueriesReturnsNamesAndParametersWithoutSql()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "list_saved_queries",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        var query = payload["savedQueries"]![0]!.AsObject();
        Assert.Equal("PEDIDOS_DO_CLIENTE", query["name"]!.GetValue<string>());
        Assert.Equal("VENDAS-DEV", query["connection"]!.GetValue<string>());
        Assert.Equal("number", query["parameters"]![0]!["type"]!.GetValue<string>());
        Assert.False(query.ContainsKey("sql"));
        Assert.Equal("VENDAS-DEV", harness.Gateway.SavedQueryListCalls.Single());
    }

    [Fact]
    public async Task RunSavedQueryPassesTypedParameterValues()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "run_saved_query",
            new Dictionary<string, object?>
            {
                ["name"] = "PEDIDOS_DO_CLIENTE",
                ["parameters"] = new Dictionary<string, object?>
                {
                    ["CLIENTE_ID"] = 42,
                    ["VALOR"] = 1.5,
                    ["NOME"] = "ana",
                    ["INICIO"] = "2026-01-31",
                    ["NADA"] = null,
                },
            },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var (name, values) = harness.Gateway.SavedQueryRuns.Single();
        Assert.Equal("PEDIDOS_DO_CLIENTE", name);
        Assert.Equal(42L, values["CLIENTE_ID"]);
        Assert.Equal(1.5m, values["VALOR"]);
        Assert.Equal("ana", values["NOME"]);
        Assert.Equal("2026-01-31", values["INICIO"]);
        Assert.Null(values["NADA"]);
    }

    [Fact]
    public async Task RunSavedQueryWithoutParametersSendsAnEmptySet()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "run_saved_query",
            new Dictionary<string, object?> { ["name"] = "PEDIDOS_DO_CLIENTE" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        Assert.Empty(harness.Gateway.SavedQueryRuns.Single().Parameters);
    }

    [Fact]
    public async Task GetSourceReturnsLinesAndNextStartLine()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "get_source",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["object"] = "APP.V_CLIENTE" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        Assert.Equal(5, payload["totalLines"]!.GetValue<int>());
        Assert.Equal(3, payload["nextStartLine"]!.GetValue<int>());
        Assert.Equal("SELECT 1", payload["lines"]![0]!.GetValue<string>());
        Assert.Equal(("APP.V_CLIENTE", 1, 400), harness.Gateway.SourceCalls.Single());
    }

    [Fact]
    public async Task ExplainQueryReturnsPlanLinesAndGatewaySeesClientIdentity()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (client, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "explain_query",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["sql"] = "select * from cliente" },
            cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        Assert.Equal("TABLE ACCESS FULL CLIENTE", payload["plan"]![0]!.GetValue<string>());
        Assert.Single(payload["plan"]!.AsArray());
        Assert.True(payload.ContainsKey("elapsedMs"));
        Assert.Contains(harness.Gateway.Seen.ToArray(), c => c.ClientId == client.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadOnlyFlowsFromTheStoredClientToTheGatewayContext(bool readOnly)
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (client, token) = harness.AddClient(readOnly: readOnly);
        await using var mcp = await ConnectAsync(harness.Port, token);

        await mcp.CallToolAsync(
            "run_query",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["sql"] = "select 1 from dual" },
            cancellationToken: Ct());

        var seen = harness.Gateway.Seen.ToArray().Last(c => c.ClientId == client.Id);
        Assert.Equal(readOnly, seen.ReadOnly);
    }

    [Fact]
    public async Task GatewayRefusalComesBackAsErrorWithReason()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        harness.Gateway.Query = GatewayResult<QueryResult>.Failure(
            RequestOutcome.Blocked,
            BlockReason.PermissionDenied,
            "Enable UPDATE for this connection in Doorman.",
            "UPDATE");
        var (_, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        var result = await mcp.CallToolAsync(
            "run_query",
            new Dictionary<string, object?> { ["connection"] = "VENDAS-DEV", ["sql"] = "select 1 from dual" },
            cancellationToken: Ct());

        Assert.True(result.IsError == true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        Assert.Equal("Blocked", payload["outcome"]!.GetValue<string>());
        Assert.Equal("PermissionDenied", payload["reason"]!.GetValue<string>());
        Assert.Equal("UPDATE", payload["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListConnectionsReturnsInstructions()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);
        await using var mcp = await ConnectAsync(harness.Port, token: null);

        var result = await mcp.CallToolAsync("list_connections", cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(TextOf(result))!.AsObject();
        var item = payload["connections"]!.AsArray()[0]!;
        Assert.Equal("Orders tables start with ORD_.", item["instructions"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnonymousCallUsesAgentNameWhenTokensAreOptional()
    {
        await using var harness = await Harness.StartAsync(requireToken: false);
        await using var mcp = await ConnectAsync(harness.Port, token: null);

        var result = await mcp.CallToolAsync("list_connections", cancellationToken: Ct());

        Assert.True(result.IsError != true);
        var seen = harness.Gateway.Seen.ToArray().Last();
        Assert.Null(seen.ClientId);
        Assert.Equal("test-agent", seen.Name);
    }

    [Fact]
    public async Task ClientTokenRequirementCanBeToggledWhileRunning()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);

        using (var refused = await PostAsync(harness.Port))
        {
            Assert.Equal(401, (int)refused.StatusCode);
        }

        harness.Settings.Current = harness.Settings.Current with { RequireClientToken = false };

        using var accepted = await PostAsync(harness.Port);
        Assert.NotEqual(401, (int)accepted.StatusCode);
    }

    [Fact]
    public async Task LastSeenIsUpdatedAtMostOncePerMinute()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);
        var (client, token) = harness.AddClient();
        await using var mcp = await ConnectAsync(harness.Port, token);

        await mcp.ListToolsAsync(cancellationToken: Ct());
        await mcp.CallToolAsync("list_connections", cancellationToken: Ct());
        await mcp.CallToolAsync("list_connections", cancellationToken: Ct());

        Assert.Equal(new[] { client.Id }, harness.Clients.TouchedIds.ToArray());
    }

    [Fact]
    public async Task SecondServerOnSamePortReportsErrorWithoutThrowing()
    {
        await using var first = await Harness.StartAsync(requireToken: true);

        await using var second = new Harness(first.Port, requireToken: true);
        await second.Server.StartAsync(Ct());

        Assert.False(second.Server.IsRunning);
        Assert.Null(second.Server.Port);
        Assert.False(string.IsNullOrWhiteSpace(second.Server.LastError));
        Assert.True(first.Server.IsRunning);
    }

    [Fact]
    public async Task StopThenStartAgainWorks()
    {
        await using var harness = await Harness.StartAsync(requireToken: true);

        await harness.Server.StopAsync();
        Assert.False(harness.Server.IsRunning);
        Assert.Null(harness.Server.Port);

        await harness.Server.StopAsync();

        await harness.Server.StartAsync(Ct());
        Assert.True(harness.Server.IsRunning, harness.Server.LastError);
        Assert.NotNull(harness.Server.Port);
        Assert.Null(harness.Server.LastError);

        using var response = await PostAsync(harness.Server.Port!.Value);
        Assert.Equal(401, (int)response.StatusCode);
    }

    private static CancellationToken Ct()
    {
        var cts = new CancellationTokenSource(TestTimeout);
        return cts.Token;
    }

    private static string TextOf(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private static async Task<HttpResponseMessage> PostAsync(int port, string? token = null, string? origin = null)
    {
        using var http = new HttpClient { Timeout = TestTimeout };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp")
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await http.SendAsync(request);
    }

    private static async Task<McpClient> ConnectAsync(int port, string? token)
    {
        var headers = new Dictionary<string, string>();
        if (token is not null)
        {
            headers["Authorization"] = "Bearer " + token;
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{port}/mcp"),
                AdditionalHeaders = headers,
            },
            NullLoggerFactory.Instance);

        var options = new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "test-agent", Version = "9.9.9" },
        };

        return await McpClient.CreateAsync(transport, options, NullLoggerFactory.Instance, Ct());
    }

    /// <summary>A running server with fake collaborators.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly FakeTokenService _tokens = new();

        internal Harness(int port, bool requireToken)
        {
            Settings = new FakeSettings(new AppSettings { Port = port, RequireClientToken = requireToken });
            Server = new DoormanMcpServer(
                Gateway,
                Clients,
                _tokens,
                Activity,
                Settings,
                TimeProvider.System,
                NullLoggerFactory.Instance);
        }

        public FakeGateway Gateway { get; } = new();

        public FakeClientRepository Clients { get; } = new();

        public FakeActivityMonitor Activity { get; } = new();

        public FakeSettings Settings { get; }

        public DoormanMcpServer Server { get; }

        public int Port => Server.Port ?? throw new InvalidOperationException("Server is not running.");

        public static async Task<Harness> StartAsync(bool requireToken)
        {
            var harness = new Harness(0, requireToken);
            await harness.Server.StartAsync(Ct());
            Assert.True(harness.Server.IsRunning, harness.Server.LastError);
            return harness;
        }

        public (AiClient Client, string Token) AddClient(bool enabled = true, IReadOnlyList<Guid>? allowed = null, bool readOnly = false)
        {
            var generated = _tokens.Generate();
            var client = new AiClient
            {
                Name = "Claude test",
                Kind = AiClientKind.ClaudeCode,
                TokenHash = generated.Hash,
                TokenPrefix = generated.Prefix,
                IsEnabled = enabled,
                AllowedConnectionIds = allowed ?? [],
                ReadOnly = readOnly,
            };
            Clients.Save(client);
            return (client, generated.Token);
        }

        public async ValueTask DisposeAsync() => await Server.DisposeAsync();
    }
}
