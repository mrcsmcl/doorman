using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Doorman.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Doorman.Mcp;

/// <summary>
/// Hosts the MCP Streamable HTTP endpoint ("/mcp") inside the desktop app. Kestrel listens only on the
/// IPv4 and IPv6 loopback addresses. Every request passes the Origin check and the client-token check
/// before the MCP handler runs (docs/PLAN.md sections 5 and 6).
/// </summary>
public sealed class DoormanMcpServer : Doorman.Core.IMcpServer, IAsyncDisposable
{
    private const string EndpointPath = "/mcp";

    private readonly IQueryGateway _gateway;
    private readonly IClientRepository _clients;
    private readonly IClientTokenService _tokens;
    private readonly IActivityMonitor _activity;
    private readonly ISettingsStore _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ClientAuthenticator _authenticator;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;

    /// <summary>Creates the server. Nothing listens until <see cref="StartAsync"/> is called.</summary>
    public DoormanMcpServer(
        IQueryGateway gateway,
        IClientRepository clients,
        IClientTokenService tokens,
        IActivityMonitor activity,
        ISettingsStore settings,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory)
    {
        _gateway = gateway;
        _clients = clients;
        _tokens = tokens;
        _activity = activity;
        _settings = settings;
        _timeProvider = timeProvider;
        _loggerFactory = loggerFactory;
        _authenticator = new ClientAuthenticator(
            clients,
            tokens,
            settings,
            timeProvider,
            loggerFactory.CreateLogger<ClientAuthenticator>());
    }

    /// <inheritdoc />
    public bool IsRunning { get; private set; }

    /// <inheritdoc />
    public int? Port { get; private set; }

    /// <inheritdoc />
    public string? LastError { get; private set; }

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    /// <summary>
    /// Reads the port from the settings and starts listening on loopback. A port of 0 picks a free port,
    /// reported in <see cref="Port"/>. A busy port is reported in <see cref="LastError"/> without throwing.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_app is not null)
            {
                return;
            }

            WebApplication? app = null;
            int port = 0;
            try
            {
                var requestedPort = _settings.Load().Port;
                port = requestedPort == 0 ? ReserveFreePort() : requestedPort;
                app = BuildApplication(port);
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await DisposeQuietlyAsync(app).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await DisposeQuietlyAsync(app).ConfigureAwait(false);
                IsRunning = false;
                Port = null;
                LastError = $"Port {port} could not be opened. Another program may be using it ({ex.GetType().Name}).";
                RaiseStateChanged();
                return;
            }

            _app = app;
            Port = port;
            LastError = null;
            IsRunning = true;
            RaiseStateChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops listening and disposes the host. Calling it when stopped does nothing.</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var app = _app;
            if (app is null)
            {
                return;
            }

            _app = null;
            IsRunning = false;
            Port = null;
            try
            {
                await app.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }

            RaiseStateChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private WebApplication BuildApplication(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            if (Socket.OSSupportsIPv6)
            {
                // Optional: clients that resolve "localhost" to ::1 connect without a fallback delay.
                options.Listen(IPAddress.IPv6Loopback, port);
            }
        });

        // ASP.NET logging goes through the caller's factory, warnings and above only.
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton<ILoggerProvider>(new ForwardingLoggerProvider(_loggerFactory));

        builder.Services.AddSingleton<IQueryGateway>(_gateway);
        builder.Services.AddSingleton<IClientRepository>(_clients);
        builder.Services.AddSingleton<IClientTokenService>(_tokens);
        builder.Services.AddSingleton<IActivityMonitor>(_activity);
        builder.Services.AddSingleton<ISettingsStore>(_settings);
        builder.Services.AddSingleton(_timeProvider);
        builder.Services.AddHttpContextAccessor();

        var version = typeof(DoormanMcpServer).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "Doorman", Version = version };
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateful)
            .WithTools<DoormanTools>();

        var app = builder.Build();
        var authenticator = _authenticator;

        app.Use(async (context, next) =>
        {
            if (!RequestGuard.IsOriginAllowed(context.Request.Headers["Origin"], port))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var caller = authenticator.Authenticate(context.Request.Headers["Authorization"]);
            if (caller is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                return;
            }

            context.Items[RequestCaller.ItemKey] = caller;
            await next(context).ConfigureAwait(false);
        });

        app.MapMcp(EndpointPath);
        return app;
    }

    /// <summary>Asks the OS for a free loopback port. Used only when the configured port is 0.</summary>
    private static int ReserveFreePort()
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

    private static async Task DisposeQuietlyAsync(WebApplication? app)
    {
        if (app is not null)
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
