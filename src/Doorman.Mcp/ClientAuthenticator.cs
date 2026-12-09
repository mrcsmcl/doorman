using System.Collections.Concurrent;
using Doorman.Core;
using Microsoft.Extensions.Logging;

namespace Doorman.Mcp;

/// <summary>
/// Resolves the caller of each HTTP request from its bearer token (docs/PLAN.md section 5).
/// Tokens are never logged; only their SHA-256 is looked up.
/// </summary>
internal sealed class ClientAuthenticator
{
    private const string BearerScheme = "Bearer ";
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly IClientRepository _clients;
    private readonly IClientTokenService _tokens;
    private readonly ISettingsStore _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastTouched = new();

    internal ClientAuthenticator(
        IClientRepository clients,
        IClientTokenService tokens,
        ISettingsStore settings,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _clients = clients;
        _tokens = tokens;
        _settings = settings;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Returns the caller, or null when the request must get HTTP 401. A token that is unknown or belongs to a
    /// disabled client is always refused. Without a token the request is refused only while
    /// <see cref="AppSettings.RequireClientToken"/> is on.
    /// </summary>
    internal RequestCaller? Authenticate(string? authorization)
    {
        var requireToken = _settings.Load().RequireClientToken;
        var token = ExtractBearerToken(authorization);
        if (token is null)
        {
            return requireToken ? null : new RequestCaller(null);
        }

        var client = _clients.FindByTokenHash(_tokens.Hash(token));
        if (client is null || !client.IsEnabled)
        {
            return null;
        }

        TouchLastSeen(client.Id);
        return new RequestCaller(client);
    }

    private static string? ExtractBearerToken(string? authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization) ||
            !authorization.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization[BearerScheme.Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    private void TouchLastSeen(Guid clientId)
    {
        var now = _timeProvider.GetUtcNow();
        if (_lastTouched.TryGetValue(clientId, out var last) && now - last < TouchInterval)
        {
            return;
        }

        _lastTouched[clientId] = now;
        try
        {
            _clients.TouchLastSeen(clientId, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not update the last-seen time of a client ({ExceptionType}).", ex.GetType().Name);
        }
    }
}
