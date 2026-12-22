namespace Doorman.Core;

public enum AppEventType
{
    VaultCreated,
    VaultUnlocked,
    VaultLocked,
    VaultUnlockFailed,
    VaultErased,
    MasterPasswordChanged,
    WindowsUnlockEnabled,
    WindowsUnlockDisabled,
    ConnectionCreated,
    ConnectionUpdated,
    ConnectionDeleted,
    ConnectionEnabled,
    ConnectionDisabled,
    PermissionsChanged,
    ClientCreated,
    ClientUpdated,
    ClientTokenRegenerated,
    ClientDeleted,
    SettingsChanged,
    ServerStarted,
    ServerStopped,
    ServerFailed,
    Paused,
    Resumed,
    ApprovalGranted,
    ApprovalDenied,
    HistoryCleared,
    BackupExported,
    BackupImported,
    PlaintextExported,
    PasswordCopied,
    ClientConfigWritten,
    AutoBackupFailed,
    SavedQueryChanged,
    GrantCreated,
    GrantRevoked,
}

/// <summary>Something the user (or the app itself) did. <see cref="Subject"/> is e.g. a connection name.</summary>
public sealed record AppEvent(long Id, DateTimeOffset Timestamp, AppEventType Type, string? Subject);

public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum AppLanguage
{
    System,
    Portuguese,
    English,
}

public sealed record AppSettings
{
    public int Port { get; init; } = 7410;
    public bool StartServerWithApp { get; init; } = true;
    public bool RequireClientToken { get; init; } = true;

    /// <summary>Minutes without keyboard/mouse input on Windows before locking. 0 = never.</summary>
    public int AutoLockMinutes { get; init; } = 30;

    public bool LockWithWindows { get; init; } = true;

    /// <summary>Days to keep history. 0 = forever.</summary>
    public int HistoryRetentionDays { get; init; } = 90;

    public int ApprovalTimeoutSeconds { get; init; } = 120;
    public AppTheme Theme { get; init; } = AppTheme.System;
    public bool StartWithWindows { get; init; }
    public bool StartMinimized { get; init; }
    public bool CloseToTray { get; init; } = true;

    /// <summary>Look for new versions in the GitHub releases (installed copies only).</summary>
    public bool CheckForUpdates { get; init; } = true;
    public bool NotifyBlockedRequests { get; init; }

    public bool AutoBackupEnabled { get; init; }

    /// <summary>Folder for automatic backups. Null: not chosen yet.</summary>
    public string? AutoBackupFolder { get; init; }

    /// <summary>How many automatic backup files to keep.</summary>
    public int AutoBackupKeep { get; init; } = 7;

    public DateTimeOffset? LastAutoBackupAt { get; init; }

    /// <summary>Default duration, in minutes, of an approval that covers similar requests.</summary>
    public int GrantMinutes { get; init; } = 10;

    public AppLanguage Language { get; init; } = AppLanguage.System;

    /// <summary>Maximum rows per result set in the SQL Console (separate from the AI limits of each connection).</summary>
    public int ConsoleMaxRows { get; init; } = 1000;

    /// <summary>Statement timeout, in seconds, in the SQL Console.</summary>
    public int ConsoleTimeoutSeconds { get; init; } = 60;

    /// <summary>The AI assistant. Off by default. Its key is not here: see <see cref="IAssistantStore"/>.</summary>
    public bool AssistantEnabled { get; init; }

    public AssistantProvider AssistantProvider { get; init; } = AssistantProvider.Anthropic;

    /// <summary>Base address of the provider. Empty means the provider's own.</summary>
    public string AssistantAddress { get; init; } = "";

    /// <summary>Model that reviews, generates, fixes and explains.</summary>
    public string AssistantModel { get; init; } = "claude-sonnet-5-5";

    /// <summary>Model of the inline suggestions.</summary>
    public string AssistantFastModel { get; init; } = "claude-haiku-5-5";

    /// <summary>Calls allowed per local day.</summary>
    public int AssistantDailyLimit { get; init; } = 200;

    /// <summary>Allows a masked sample of the results to go with the SQL.</summary>
    public bool AssistantSendSamples { get; init; }
}

public interface ISettingsStore
{
    event EventHandler? Changed;
    AppSettings Load();
    void Save(AppSettings settings);
}

public interface IConnectionRepository
{
    /// <summary>Raised after Save, Delete and ClearEncryptedPasswords (not after TouchLastUsed).</summary>
    event EventHandler? Changed;

    /// <summary>Ordered by name.</summary>
    IReadOnlyList<ConnectionProfile> GetAll();

    ConnectionProfile? GetById(Guid id);

    /// <summary>Case-insensitive.</summary>
    ConnectionProfile? GetByName(string name);

    /// <summary>Insert or update by Id. Throws <see cref="InvalidOperationException"/> when another connection has the same name.</summary>
    void Save(ConnectionProfile profile);

    void Delete(Guid id);
    void TouchLastUsed(Guid id, DateTimeOffset when);

    /// <summary>Used when the vault is erased.</summary>
    void ClearEncryptedPasswords();
}

public interface IClientRepository
{
    /// <summary>Raised after Save and Delete (not after TouchLastSeen).</summary>
    event EventHandler? Changed;

    /// <summary>Ordered by name.</summary>
    IReadOnlyList<AiClient> GetAll();

    AiClient? GetById(Guid id);
    AiClient? FindByTokenHash(byte[] tokenHash);
    void Save(AiClient client);
    void Delete(Guid id);
    void TouchLastSeen(Guid id, DateTimeOffset when);
}

public interface IHistoryRepository
{
    event EventHandler<HistoryEntry>? Added;

    /// <summary>Returns the new id. The raised entry carries it.</summary>
    long Add(HistoryEntry entry);

    HistoryPage Query(HistoryFilter filter);
    HistoryStats GetStats(DateTimeOffset since, DateTimeOffset until);
    int PurgeOlderThan(DateTimeOffset cutoff);
    void Clear();

    /// <summary>Sets encrypted_sql and encrypted_error to null everywhere (vault erased).</summary>
    void ClearEncryptedContent();
}

public interface IEventLog
{
    event EventHandler<AppEvent>? Added;
    void Add(AppEventType type, string? subject = null);

    /// <summary>Newest first.</summary>
    IReadOnlyList<AppEvent> Query(DateTimeOffset? from, DateTimeOffset? to, AppEventType? type, int skip, int take);
}
