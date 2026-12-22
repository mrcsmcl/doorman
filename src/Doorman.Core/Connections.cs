namespace Doorman.Core;

/// <summary>Supported database engines.</summary>
public enum DatabaseKind
{
    Oracle,
    SqlServer,

    /// <summary>Not available yet: no provider is registered, so screens do not offer it.</summary>
    PostgreSql,

    /// <summary>Not available yet: no provider is registered, so screens do not offer it.</summary>
    MySql,
}

/// <summary>Kinds of sensitive values that can be masked by content, whatever the column name.</summary>
[Flags]
public enum SensitiveValueKind
{
    None = 0,
    Cpf = 1,
    Cnpj = 2,
    Email = 4,
    Phone = 8,
}

/// <summary>What to do when the row estimate of a read cannot be obtained. Above the limit always asks for approval.</summary>
public enum EstimateFailureAction
{
    /// <summary>Run the statement anyway.</summary>
    Run,

    /// <summary>Wait for the user's approval first.</summary>
    AskApproval,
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

    /// <summary>Kinds of values masked by their content, in any column.</summary>
    public SensitiveValueKind MaskedValueKinds { get; init; } = SensitiveValueKind.None;

    /// <summary>Reads estimated to return more rows than this always wait for approval. Null turns the limit off.</summary>
    public long? MaxEstimatedRows { get; init; }

    /// <summary>What to do when <see cref="MaxEstimatedRows"/> is set and the estimate fails. Not used above the limit.</summary>
    public EstimateFailureAction EstimateFailureAction { get; init; } = EstimateFailureAction.Run;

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

    /// <summary>Alias the user picked when the full address was copied into <see cref="DataSource"/>. Null otherwise.</summary>
    public string? TnsAlias { get; init; }

    /// <summary>
    /// Extra connection string options ("key=value;..."), validated by each provider's builder.
    /// User and password keys are refused.
    /// </summary>
    public string ExtraOptions { get; init; } = "";

    public string? Username { get; init; }

    /// <summary>User for statements that change data. Null means <see cref="Username"/> is used for everything.</summary>
    public string? WriteUsername { get; init; }

    /// <summary>Password of <see cref="WriteUsername"/> encrypted with <see cref="IVault.Encrypt"/>.</summary>
    public byte[]? EncryptedWritePassword { get; init; }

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

    /// <summary>
    /// Whether the AI assistant may be used with this connection. Null means the environment's default; read it with
    /// <see cref="AllowsAssistant"/>.
    /// </summary>
    public bool? AssistantAllowed { get; init; }

    /// <summary>The owner's choice, or the default of the environment: on for development only.</summary>
    public bool AllowsAssistant() => AssistantAllowed ?? AssistantDefaultFor(Environment);

    public static bool AssistantDefaultFor(EnvironmentKind environment) => environment == EnvironmentKind.Development;

    public bool IsActiveAt(DateTimeOffset now) => IsEnabled && (EnabledUntil is null || EnabledUntil > now);
}
