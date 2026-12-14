using Doorman.Core;

namespace Doorman.Storage.Tests;

/// <summary>Builders for valid core objects used across the tests.</summary>
public static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 11, 27, 13, 5, 0, TimeSpan.Zero);

    public static ConnectionProfile Connection(string name = "VENDAS Dev", Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        Description = "Development database",
        Kind = DatabaseKind.Oracle,
        Environment = EnvironmentKind.Development,
        DataSource = "//db.local:1521/dev",
        Database = null,
        Username = "doorman_reader",
        UseWindowsAuthentication = false,
        EncryptedPassword = [1, 2, 3, 4],
        IsEnabled = true,
        EnabledUntil = null,
        LastUsedAt = null,
        Rules = new ConnectionRules(),
        Permissions = PermissionSet.ReadOnly,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    public static AiClient Client(string name = "Claude Code", byte[]? tokenHash = null, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        Kind = AiClientKind.ClaudeCode,
        TokenHash = tokenHash ?? [9, 8, 7, 6],
        TokenPrefix = "dmn_ab12",
        IsEnabled = true,
        CreatedAt = Now,
    };

    public static HistoryEntry Entry(
        DateTimeOffset timestamp,
        RequestOutcome outcome = RequestOutcome.Executed,
        Guid? connectionId = null,
        Guid? clientId = null,
        long? durationMs = null,
        string clientName = "Claude Code") => new()
    {
        Timestamp = timestamp,
        ClientId = clientId,
        ClientName = clientName,
        ConnectionId = connectionId,
        ConnectionName = "VENDAS Dev",
        Tool = "run_query",
        Operations = "Select",
        DurationMs = durationMs,
        Outcome = outcome,
    };
}
