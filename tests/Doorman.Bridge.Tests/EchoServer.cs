using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace Doorman.Bridge.Tests;

/// <summary>A tiny MCP Streamable HTTP server on 127.0.0.1 that stands in for Doorman.</summary>
internal sealed class EchoServer : IAsyncDisposable
{
    public const string ValidToken = "test-token";

    private readonly WebApplication _app;
    private bool _running = true;

    private EchoServer(WebApplication app, int port)
    {
        _app = app;
        Port = port;
        Endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
    }

    /// <summary>MCP endpoint, for example http://127.0.0.1:52000/mcp.</summary>
    public Uri Endpoint { get; }

    /// <summary>The loopback port the server listens on.</summary>
    public int Port { get; }

    /// <summary>
    /// Starts the server on loopback. A null port picks a free one. Requests need "Authorization: Bearer test-token".
    /// </summary>
    public static async Task<EchoServer> StartAsync(int? port = null, CancellationToken cancellationToken = default)
    {
        var actualPort = port ?? FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseUrls($"http://127.0.0.1:{actualPort}");
        builder.Logging.ClearProviders();
        builder.Services
            .AddMcpServer()
            .WithHttpTransport()
            .WithTools<EchoTools>();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization.ToString() != "Bearer " + ValidToken)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context).ConfigureAwait(false);
        });
        app.MapMcp("/mcp");

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        return new EchoServer(app, actualPort);
    }

    /// <summary>Stops listening. Calling it twice does nothing.</summary>
    public async Task StopAsync()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        await _app.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}

/// <summary>The single tool the fake Doorman offers.</summary>
[McpServerToolType]
internal sealed class EchoTools
{
    [McpServerTool(Name = "echo", ReadOnly = true)]
    [Description("Returns the text it receives.")]
    public string Echo([Description("Text to return.")] string text) => text;
}
