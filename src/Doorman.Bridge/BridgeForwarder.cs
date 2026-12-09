using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Doorman.Bridge;

/// <summary>
/// The stdio-side handlers of the bridge: tools/list and tools/call are forwarded to Doorman. When Doorman
/// cannot be reached, or refuses the token, the bridge answers with an empty tool list or with an error result
/// that tells the user what to do. Protocol errors from Doorman are passed on as JSON-RPC errors.
/// </summary>
public sealed class BridgeForwarder
{
    /// <summary>Name of the MCP server as seen by the AI.</summary>
    public const string ServerName = "Doorman (bridge)";

    private const string UnavailableReason = "BridgeUnavailable";
    private const string TokenRejectedReason = "TokenRejected";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IDoormanEndpoint _remote;
    private readonly BridgeOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the forwarder.</summary>
    /// <param name="remote">Doorman, or a fake in tests.</param>
    /// <param name="options">Endpoint and token variable name, used in the messages shown to the user.</param>
    /// <param name="logger">Logger; writes to stderr in the program.</param>
    public BridgeForwarder(IDoormanEndpoint remote, BridgeOptions options, ILogger logger)
    {
        _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Creates the MCP server options that route tools/list and tools/call through this forwarder.</summary>
    public McpServerOptions CreateServerOptions() => new()
    {
        ServerInfo = new Implementation
        {
            Name = ServerName,
            Version = typeof(BridgeForwarder).Assembly.GetName().Version?.ToString() ?? "0.0.0",
        },
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = ListToolsAsync,
            CallToolHandler = CallToolAsync,
        },
    };

    /// <summary>tools/list: returns Doorman's result unchanged, or an empty list when Doorman cannot answer.</summary>
    public async ValueTask<ListToolsResult> ListToolsAsync(
        RequestContext<ListToolsRequestParams> request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _remote.ListToolsAsync(request.Params ?? new ListToolsRequestParams(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsForwardable(ex, cancellationToken))
        {
            LogFailure(ex);
            return new ListToolsResult { Tools = [] };
        }
    }

    /// <summary>tools/call: forwards the request unchanged, or returns an error result when Doorman cannot answer.</summary>
    public async ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var parameters = request.Params
            ?? throw new McpProtocolException("The tools/call request has no parameters.", McpErrorCode.InvalidParams);

        try
        {
            return await _remote.CallToolAsync(parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsForwardable(ex, cancellationToken))
        {
            LogFailure(ex);
            return FailureResult(ex);
        }
    }

    /// <summary>
    /// Exceptions that the bridge answers itself. Protocol errors from Doorman and cancellation of the stdio
    /// request are not handled here; they propagate to the SDK.
    /// </summary>
    private static bool IsForwardable(Exception exception, CancellationToken cancellationToken) =>
        exception is not McpProtocolException && !cancellationToken.IsCancellationRequested;

    private CallToolResult FailureResult(Exception exception)
    {
        var (reason, message) = IsUnauthorized(exception)
            ? (TokenRejectedReason,
                "Doorman refused the token. Ask the user to create a client in Doorman > Clientes de IA " +
                $"and set the token in {_options.TokenEnvironmentVariable}.")
            : (UnavailableReason,
                $"Doorman is not running or cannot be reached at {_options.Url}. Ask the user to open Doorman.");

        var body = new JsonObject
        {
            ["outcome"] = "Failed",
            ["reason"] = reason,
            ["detail"] = null,
            ["message"] = message,
        };

        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = body.ToJsonString(JsonOptions) }],
        };
    }

    private void LogFailure(Exception exception)
    {
        if (IsUnauthorized(exception))
        {
            _logger.LogWarning("Doorman refused the bridge token (HTTP 401) at {Url}.", _options.Url);
        }
        else
        {
            _logger.LogWarning(
                "Doorman is not reachable at {Url}: {ErrorType}.",
                _options.Url,
                exception.GetType().Name);
        }

        _logger.LogDebug(exception, "Forwarding to Doorman failed.");
    }

    /// <summary>
    /// True when the chain of inner exceptions holds an HTTP 401 response, read from the StatusCode of the
    /// <see cref="HttpRequestException"/> that the SDK throws for a failed HTTP request.
    /// </summary>
    internal static bool IsUnauthorized(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException http && http.StatusCode == HttpStatusCode.Unauthorized)
            {
                return true;
            }
        }

        return false;
    }
}
