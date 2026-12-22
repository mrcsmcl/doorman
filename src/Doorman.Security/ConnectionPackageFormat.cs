namespace Doorman.Security;

// JSON shapes of a ".doorman" file (docs/PLAN.md section 19). Written with camelCase names. When reading, every
// property is nullable so that missing values can fall back to defaults; the service validates the rest.

/// <summary>Root object. Written by the service; read as <see cref="PackageBodyDto"/> after the header check.</summary>
internal sealed class PackageFileDto
{
    public string Format { get; set; } = "";
    public int Version { get; set; }
    public string ExportedAt { get; set; } = "";
    public PackageProtectionDto? Protection { get; set; }
    public List<ConnectionDto> Connections { get; set; } = [];
}

/// <summary>Root object as read: the parts after the format and version checks.</summary>
internal sealed class PackageBodyDto
{
    public string? ExportedAt { get; set; }
    public PackageProtectionDto? Protection { get; set; }
    public List<ConnectionDto>? Connections { get; set; }
}

internal sealed class PackageProtectionDto
{
    public string? Kdf { get; set; }
    public int? Iterations { get; set; }
    public string? Salt { get; set; }
    public string? Check { get; set; }
}

internal sealed class ConnectionDto
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Kind { get; set; }
    public string? Environment { get; set; }
    public string? DataSource { get; set; }
    public string? Database { get; set; }
    public string? Username { get; set; }
    public bool UseWindowsAuthentication { get; set; }

    /// <summary>Added in 0.2 (format version stays 1: older readers ignore it).</summary>
    public string? AiInstructions { get; set; }

    /// <summary>Added in 0.2 (format version stays 1: older readers ignore it).</summary>
    public bool? UseWallet { get; set; }

    /// <summary>Added in 0.3 (format version stays 1: older readers ignore it).</summary>
    public string? TnsAlias { get; set; }

    /// <summary>Added in 0.3 (format version stays 1: older readers ignore it).</summary>
    public string? ExtraOptions { get; set; }

    /// <summary>Added in 0.3 (format version stays 1: older readers ignore it).</summary>
    public string? WriteUsername { get; set; }

    /// <summary>Added in 0.4 (format version stays 1: older readers ignore it). Null means the environment's default.</summary>
    public bool? AssistantAllowed { get; set; }

    public RulesDto? Rules { get; set; }
    public Dictionary<string, PermissionDto?>? Permissions { get; set; }

    /// <summary>Base64 of the AES-GCM blob under the file key. Null when the connection has no password or the file is unprotected.</summary>
    public string? Password { get; set; }

    /// <summary>Same protection as <see cref="Password"/>, for <see cref="WriteUsername"/>. Added in 0.3.</summary>
    public string? WritePassword { get; set; }
}

internal sealed class RulesDto
{
    public int? MaxRows { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int? MaxRequestsPerMinute { get; set; }
    public int? MaxAffectedRows { get; set; }
    public bool? RequireApprovalForReads { get; set; }
    public bool? PreviewWritesBeforeApproval { get; set; }
    public List<string>? AllowedSchemas { get; set; }
    public List<string>? BlockedTables { get; set; }
    public List<string>? MaskedColumnPatterns { get; set; }

    /// <summary>Names of the masked value kinds, e.g. "Cpf". Added in 0.3.</summary>
    public List<string>? MaskedValueKinds { get; set; }

    /// <summary>Added in 0.3.</summary>
    public long? MaxEstimatedRows { get; set; }

    /// <summary>Added in 0.3.</summary>
    public string? EstimateFailureAction { get; set; }
}

internal sealed class PermissionDto
{
    public bool? IsAllowed { get; set; }
    public bool? RequiresApproval { get; set; }
}
