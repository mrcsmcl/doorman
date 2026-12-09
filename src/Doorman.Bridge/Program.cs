using Doorman.Bridge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

// stdout is reserved for the MCP protocol: every log line goes to stderr.
var parsed = BridgeArguments.Parse(args);
if (parsed.Error is not null)
{
    Console.Error.WriteLine("Doorman.Bridge: " + parsed.Error);
    Console.Error.WriteLine(BridgeArguments.Usage);
    return 2;
}

if (parsed.ShowHelp)
{
    Console.Error.WriteLine(BridgeArguments.Usage);
    return 0;
}

var options = parsed.Options!;

var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
builder.Logging.ClearProviders();
builder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(options.Verbose ? LogLevel.Debug : LogLevel.Warning);
// The SDK logs every failed connection attempt with its full stack trace; the bridge logs a short warning instead.
builder.Logging.AddFilter("ModelContextProtocol", options.Verbose ? LogLevel.Debug : LogLevel.Critical);
using var host = builder.Build();

var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
var logger = loggerFactory.CreateLogger("Doorman.Bridge");

// The token is read here and passed on only as the Authorization header; it is never logged.
var token = Environment.GetEnvironmentVariable(options.TokenEnvironmentVariable);
if (string.IsNullOrWhiteSpace(token))
{
    logger.LogWarning(
        "No token in {Variable}; requests are sent without Authorization.",
        options.TokenEnvironmentVariable);
}

await using var endpoint = new DoormanEndpoint(options.Url, token, loggerFactory);
var forwarder = new BridgeForwarder(endpoint, options, loggerFactory.CreateLogger<BridgeForwarder>());
var serverOptions = forwarder.CreateServerOptions();

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

await using var server = McpServer.Create(
    new StdioServerTransport(serverOptions, loggerFactory),
    serverOptions,
    loggerFactory,
    serviceProvider: null);

try
{
    await server.RunAsync(shutdown.Token).ConfigureAwait(false);
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    // Ctrl+C: stop quietly.
}

return 0;
