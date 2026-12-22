using System.Text.Json.Serialization;

namespace Doorman.Security;

// JSON shapes of a "doorman-json" file (docs/PLAN.md section 19). Written with camelCase names, indented.
//
// The file is plain text that any program of the same Windows user can read, so these classes are an explicit
// allowlist: a property added to a Core record does not reach the file until it is mapped here, and the drift test
// (JsonExportServiceTests) fails until it is mapped or excluded with a reason. Never serialize the Core records
// themselves into this file. When reading, every property is nullable so that missing values fall back to defaults.

/// <summary>Root object.</summary>
internal sealed class JsonFileDto
{
    public string? Format { get; set; }
    public int? Version { get; set; }
    public string? ExportedAt { get; set; }
    public List<JsonConnectionDto?>? Connections { get; set; }

    /// <summary>Only when the person ticked "clientes de IA". Ignored on import.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonClientDto?>? Clients { get; set; }

    /// <summary>Only when the person ticked "configurações". Ignored on import.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonSettingsDto? Settings { get; set; }
}

internal sealed class JsonConnectionDto
{
    /// <summary>Only links <see cref="JsonClientDto.AllowedConnectionIds"/> to this entry; a new id is made on import.</summary>
    public Guid? Id { get; set; }

    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? AiInstructions { get; set; }
    public string? Kind { get; set; }
    public string? Environment { get; set; }
    public string? DataSource { get; set; }
    public string? Database { get; set; }
    public string? TnsAlias { get; set; }
    public string? ExtraOptions { get; set; }
    public string? Username { get; set; }
    public string? WriteUsername { get; set; }
    public bool? UseWindowsAuthentication { get; set; }
    public bool? UseWallet { get; set; }

    /// <summary>Null means the environment's default.</summary>
    public bool? AssistantAllowed { get; set; }

    public RulesDto? Rules { get; set; }
    public Dictionary<string, PermissionDto?>? Permissions { get; set; }
    public List<JsonSavedQueryDto?>? SavedQueries { get; set; }

    /// <summary>Plain text. Written only when the person asked for passwords and the connection has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Password { get; set; }

    /// <summary>Plain text, for <see cref="WriteUsername"/>. Same rule as <see cref="Password"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WritePassword { get; set; }
}

internal sealed class JsonSavedQueryDto
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Sql { get; set; }
    public List<JsonQueryParameterDto?>? Parameters { get; set; }
}

internal sealed class JsonQueryParameterDto
{
    public string? Name { get; set; }
    public string? Type { get; set; }
    public bool? Required { get; set; }
    public string? DefaultValue { get; set; }
}

/// <summary>An AI client without its token: neither the hash nor the prefix leave the vault.</summary>
internal sealed class JsonClientDto
{
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public bool? IsEnabled { get; set; }
    public bool? ReadOnly { get; set; }

    /// <summary>Ids of <see cref="JsonConnectionDto.Id"/> (or of connections left out of the file). Empty means all.</summary>
    public List<Guid>? AllowedConnectionIds { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
}

/// <summary>The assistant's key is never written, not even with the passwords.</summary>
internal sealed class JsonSettingsDto
{
    public int? Port { get; set; }
    public bool? StartServerWithApp { get; set; }
    public bool? RequireClientToken { get; set; }
    public int? AutoLockMinutes { get; set; }
    public bool? LockWithWindows { get; set; }
    public int? HistoryRetentionDays { get; set; }
    public int? ApprovalTimeoutSeconds { get; set; }
    public string? Theme { get; set; }
    public bool? StartWithWindows { get; set; }
    public bool? StartMinimized { get; set; }
    public bool? CloseToTray { get; set; }
    public bool? CheckForUpdates { get; set; }
    public bool? NotifyBlockedRequests { get; set; }
    public bool? AutoBackupEnabled { get; set; }
    public string? AutoBackupFolder { get; set; }
    public int? AutoBackupKeep { get; set; }
    public DateTimeOffset? LastAutoBackupAt { get; set; }
    public int? GrantMinutes { get; set; }
    public string? Language { get; set; }
    public int? ConsoleMaxRows { get; set; }
    public int? ConsoleTimeoutSeconds { get; set; }
    public bool? AssistantEnabled { get; set; }
    public string? AssistantProvider { get; set; }
    public string? AssistantAddress { get; set; }
    public string? AssistantModel { get; set; }
    public string? AssistantFastModel { get; set; }
    public int? AssistantDailyLimit { get; set; }
    public bool? AssistantSendSamples { get; set; }
}
