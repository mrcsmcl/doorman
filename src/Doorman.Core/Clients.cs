namespace Doorman.Core;

public enum AiClientKind
{
    ClaudeCode,
    ClaudeDesktop,
    Cursor,
    VsCode,
    CodexCli,
    GeminiCli,
    Other,
}

/// <summary>An AI tool registered to use Doorman. Only the SHA-256 of its token is stored.</summary>
public sealed record AiClient
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public AiClientKind Kind { get; init; }
    public required byte[] TokenHash { get; init; }

    /// <summary>First 8 characters of the token, for display ("dmn_ab12").</summary>
    public required string TokenPrefix { get; init; }

    public bool IsEnabled { get; init; } = true;

    /// <summary>Connections this client may use. Empty means all.</summary>
    public IReadOnlyList<Guid> AllowedConnectionIds { get; init; } = [];

    /// <summary>The client may only read, even on connections that allow writes.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Configuration files Doorman wrote for this client.</summary>
    public IReadOnlyList<ClientConfigTarget> ConfigTargets { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSeenAt { get; init; }
}

/// <summary>A configuration file Doorman wrote for an AI tool, and when.</summary>
public sealed record ClientConfigTarget(string Tool, string FilePath, DateTimeOffset WrittenAt);

/// <summary>Who is making a request, as resolved by the MCP layer.</summary>
public sealed record ClientContext
{
    /// <summary>Registered client id; null for anonymous requests (token not required).</summary>
    public Guid? ClientId { get; init; }

    /// <summary>Registered client name, or the agent-reported name for anonymous requests.</summary>
    public required string Name { get; init; }

    /// <summary>clientInfo.name from the MCP initialize request.</summary>
    public string? AgentName { get; init; }

    /// <summary>clientInfo.version from the MCP initialize request.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>MCP session id (Mcp-Session-Id header).</summary>
    public string? SessionId { get; init; }

    /// <summary>Connections this client may use. Empty means all.</summary>
    public IReadOnlyList<Guid> AllowedConnectionIds { get; init; } = [];

    /// <summary>From <see cref="AiClient.ReadOnly"/>: only plain reads, whatever the connection allows.</summary>
    public bool ReadOnly { get; init; }

    public string SessionKey => SessionId ?? ClientId?.ToString() ?? Name;

    public bool MayUse(Guid connectionId) =>
        AllowedConnectionIds.Count == 0 || AllowedConnectionIds.Contains(connectionId);
}

public sealed record GeneratedToken(string Token, byte[] Hash, string Prefix);

public interface IClientTokenService
{
    /// <summary>New token "dmn_" + 32 random bytes in base64url (no padding), its SHA-256 and its first 8 characters.</summary>
    GeneratedToken Generate();

    /// <summary>SHA-256 of the UTF-8 bytes of the token.</summary>
    byte[] Hash(string token);
}
