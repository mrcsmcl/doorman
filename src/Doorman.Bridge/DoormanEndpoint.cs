using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Doorman.Bridge;

/// <summary>The part of Doorman the bridge forwards to. Implemented by <see cref="DoormanEndpoint"/>; faked in tests.</summary>
public interface IDoormanEndpoint
{
    /// <summary>Forwards a tools/list request and returns Doorman's result unchanged.</summary>
    Task<ListToolsResult> ListToolsAsync(ListToolsRequestParams request, CancellationToken cancellationToken);

    /// <summary>Forwards a tools/call request and returns Doorman's result unchanged.</summary>
    Task<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps one MCP client session open to Doorman over Streamable HTTP. The session is created on first use.
/// When a request fails for a reason other than a protocol error or cancellation, the session is dropped and
/// the next request connects again. The token is sent only in the Authorization header and is never logged.
/// </summary>
public sealed class DoormanEndpoint : IDoormanEndpoint, IAsyncDisposable
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

    private readonly Uri _url;
    private readonly string? _token;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpClient? _client;
    private bool _disposed;

    /// <summary>Creates the endpoint. Nothing is contacted until the first request.</summary>
    /// <param name="url">Doorman MCP endpoint.</param>
    /// <param name="token">Client token, or null to send requests without Authorization.</param>
    /// <param name="loggerFactory">Logger factory for the MCP client and transport.</param>
    public DoormanEndpoint(Uri url, string? token, ILoggerFactory loggerFactory)
    {
        _url = url ?? throw new ArgumentNullException(nameof(url));
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    }

    /// <inheritdoc />
    public async Task<ListToolsResult> ListToolsAsync(ListToolsRequestParams request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.ListToolsAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldDropSession(ex, cancellationToken))
        {
            await DropAsync(client).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.CallToolAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldDropSession(ex, cancellationToken))
        {
            await DropAsync(client).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            var client = _client;
            _client = null;
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private async Task<McpClient> GetClientAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                return _client;
            }

            var headers = new Dictionary<string, string>();
            if (_token is not null)
            {
                headers["Authorization"] = "Bearer " + _token;
            }

            var transport = new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = _url,
                    Name = "Doorman.Bridge",
                    AdditionalHeaders = headers,
                    ConnectionTimeout = ConnectionTimeout,
                },
                _loggerFactory);

            try
            {
                var clientOptions = new McpClientOptions
                {
                    ClientInfo = new Implementation
                    {
                        Name = "Doorman.Bridge",
                        Version = typeof(DoormanEndpoint).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                    },
                };

                _client = await McpClient.CreateAsync(transport, clientOptions, _loggerFactory, cancellationToken)
                    .ConfigureAwait(false);
                return _client;
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DropAsync(McpClient client)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
            }
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The session is already broken; disposing it again is best effort.
        }
    }

    private static bool ShouldDropSession(Exception exception, CancellationToken cancellationToken) =>
        exception is not McpProtocolException && !cancellationToken.IsCancellationRequested;
}
