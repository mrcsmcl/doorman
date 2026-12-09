namespace Doorman.Core;

/// <summary>Supported database engines.</summary>
public enum DatabaseKind
{
    Oracle,
    SqlServer,
}

/// <summary>Environment a connection points to. Production gets stricter defaults.</summary>
public enum EnvironmentKind
{
    Development,
    Staging,
    Production,
}

/// <summary>Per-connection limits and filters enforced by the gateway.</summary>
public sealed record ConnectionRules
{
    public static IReadOnlyList<string> DefaultMaskedColumnPatterns { get; } =
        ["*CPF*", "NOME", "*EMAIL*", "*TELEFONE*", "*CELULAR*"];

    /// <summary>Maximum rows returned per result set.</summary>
    public int MaxRows { get; init; } = 500;

    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Requests per connection in a sliding 60-second window.</summary>
    public int MaxRequestsPerMinute { get; init; } = 30;

    /// <summary>Total rows that INSERT/UPDATE/DELETE/MERGE may affect in one call before everything is rolled back.</summary>
    public int MaxAffectedRows { get; init; } = 100;

    /// <summary>When true, even plain reads wait for the user's approval.</summary>
    public bool RequireApprovalForReads { get; init; }

    /// <summary>
    /// When an approval is needed and every statement is INSERT/UPDATE/DELETE/MERGE, run them first in an open
    /// transaction and show the affected row count in the approval; approve = commit, deny or expire = rollback.
    /// Rows stay locked while the user decides. Off by default.
    /// </summary>
    public bool PreviewWritesBeforeApproval { get; init; }

    /// <summary>Schemas the AI may reference. Empty means any schema.</summary>
    public IReadOnlyList<string> AllowedSchemas { get; init; } = [];

    /// <summary>Table patterns ("TABLE" or "SCHEMA.TABLE", '*' wildcard, case-insensitive) the AI may not touch.</summary>
    public IReadOnlyList<string> BlockedTables { get; init; } = [];

    /// <summary>Column name patterns ('*' wildcard, case-insensitive) whose values are masked in results.</summary>
    public IReadOnlyList<string> MaskedColumnPatterns { get; init; } = DefaultMaskedColumnPatterns;

    public static ConnectionRules DefaultsFor(EnvironmentKind environment) =>
        environment == EnvironmentKind.Production
            ? new ConnectionRules { RequireApprovalForReads = true }
            : new ConnectionRules();
}

/// <summary>A saved database connection. The password is only ever stored encrypted by the vault.</summary>
public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Unique, case-insensitive name. This is what the AI uses to refer to the connection.</summary>
    public required string Name { get; init; }

    /// <summary>Free text shown to the AI (e.g. "Sales development database").</summary>
    public string Description { get; init; } = "";

    /// <summary>Longer guidance for the AI about this database (naming conventions, key columns...). Returned by list_connections.</summary>
    public string AiInstructions { get; init; } = "";

    public DatabaseKind Kind { get; init; }

    public EnvironmentKind Environment { get; init; } = EnvironmentKind.Development;

    /// <summary>
    /// Oracle: EZConnect ("host:port/service") or a full TNS descriptor.
    /// SQL Server: "server", "server\instance" or "server,port".
    /// </summary>
    public required string DataSource { get; init; }

    /// <summary>SQL Server initial catalog. Unused for Oracle.</summary>
    public string? Database { get; init; }

    public string? Username { get; init; }

    /// <summary>SQL Server only: use the Windows identity of the Doorman process instead of a password.</summary>
    public bool UseWindowsAuthentication { get; init; }

    /// <summary>
    /// Oracle only: authenticate with the Oracle wallet (secure external password store, "User Id=/") found with
    /// the TNS alias, so Doorman stores no database password.
    /// </summary>
    public bool UseWallet { get; init; }

    /// <summary>Password encrypted with <see cref="IVault.Encrypt"/>. Null when there is no password.</summary>
    public byte[]? EncryptedPassword { get; init; }

    public bool IsEnabled { get; init; }

    /// <summary>When set, the connection turns itself off at this moment ("activate for 1 hour").</summary>
    public DateTimeOffset? EnabledUntil { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    public ConnectionRules Rules { get; init; } = new();

    public PermissionSet Permissions { get; init; } = PermissionSet.ReadOnly;

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public bool IsActiveAt(DateTimeOffset now) => IsEnabled && (EnabledUntil is null || EnabledUntil > now);
}
