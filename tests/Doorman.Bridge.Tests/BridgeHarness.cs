using System.IO.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Doorman.Bridge.Tests;

/// <summary>
/// Runs the bridge's MCP server over in-memory pipes and connects an MCP client to it, so the tests talk to the
/// bridge the way an AI talks to it over stdio.
/// </summary>
internal sealed class BridgeHarness : IAsyncDisposable
{
    private readonly Pipe _clientToBridge = new();
    private readonly Pipe _bridgeToClient = new();
    private readonly DoormanEndpoint _endpoint;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly McpServer _server;
    private readonly Task _serverRun;
    private McpClient? _client;

    private BridgeHarness(BridgeOptions options, string? token)
    {
        _endpoint = new DoormanEndpoint(options.Url, token, NullLoggerFactory.Instance);
        var forwarder = new BridgeForwarder(_endpoint, options, NullLogger.Instance);
        var serverOptions = forwarder.CreateServerOptions();

        _server = McpServer.Create(
            new StreamServerTransport(
                _clientToBridge.Reader.AsStream(),
                _bridgeToClient.Writer.AsStream(),
                BridgeForwarder.ServerName,
                NullLoggerFactory.Instance),
            serverOptions,
            NullLoggerFactory.Instance,
            serviceProvider: null);
        _serverRun = _server.RunAsync(_shutdown.Token);
    }

    /// <summary>The MCP client that plays the AI.</summary>
    public McpClient Client => _client ?? throw new InvalidOperationException("The client is not connected.");

    /// <summary>Creates the bridge and connects the client to it.</summary>
    public static async Task<BridgeHarness> StartAsync(BridgeOptions options, string? token, CancellationToken cancellationToken)
    {
        var harness = new BridgeHarness(options, token);
        try
        {
            harness._client = await McpClient.CreateAsync(
                new StreamClientTransport(
                    harness._clientToBridge.Writer.AsStream(),
                    harness._bridgeToClient.Reader.AsStream(),
                    NullLoggerFactory.Instance),
                new McpClientOptions { ClientInfo = new Implementation { Name = "bridge-test-client", Version = "1.0.0" } },
                NullLoggerFactory.Instance,
                cancellationToken).ConfigureAwait(false);
            return harness;
        }
        catch
        {
            await harness.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }

        _clientToBridge.Writer.Complete();
        _bridgeToClient.Writer.Complete();
        await _shutdown.CancelAsync().ConfigureAwait(false);
        try
        {
            await _serverRun.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when the server is shut down.
        }

        await _server.DisposeAsync().ConfigureAwait(false);
        await _endpoint.DisposeAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }
}
