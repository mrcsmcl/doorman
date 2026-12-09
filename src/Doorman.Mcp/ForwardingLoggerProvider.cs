using Microsoft.Extensions.Logging;

namespace Doorman.Mcp;

/// <summary>Sends ASP.NET's own log messages to the caller's <see cref="ILoggerFactory"/>. It does not own the factory.</summary>
internal sealed class ForwardingLoggerProvider(ILoggerFactory factory) : ILoggerProvider
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => factory.CreateLogger(categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
