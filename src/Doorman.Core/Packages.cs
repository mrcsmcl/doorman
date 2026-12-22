namespace Doorman.Core;

/// <summary>One connection read from a shared file. <see cref="Password"/> is plain text, in memory only.</summary>
public sealed record ConnectionPackageItem(ConnectionProfile Profile, string? Password, string? WritePassword = null);

/// <summary>Contents of a ".doorman" file (docs/PLAN.md section 19).</summary>
public sealed record ConnectionPackage(
    IReadOnlyList<ConnectionPackageItem> Items,
    bool PasswordsIncluded,
    DateTimeOffset ExportedAt);

/// <summary>
/// Shares connections between people/computers through a JSON file: definition, rules and permissions,
/// and optionally the passwords, protected by a password chosen for the file (not the master password).
/// History, AI clients, settings and local state (enabled flag, last use, ids) are never exported.
/// </summary>
public interface IConnectionPackageService
{
    /// <summary>
    /// Builds the file content. With <paramref name="packagePassword"/> null, passwords are left out.
    /// Otherwise (minimum 8 characters) each saved password is decrypted with the vault and re-encrypted
    /// with a key derived from <paramref name="packagePassword"/>; requires an unlocked vault.
    /// </summary>
    string Export(IReadOnlyList<ConnectionProfile> profiles, string? packagePassword);

    /// <summary>True when the file contains protected passwords, so <see cref="Read"/> needs the file password.</summary>
    bool RequiresPassword(string content);

    /// <summary>
    /// Parses the file. Returned profiles have new ids, are disabled, and have no EncryptedPassword (the caller
    /// encrypts <see cref="ConnectionPackageItem.Password"/> with its own vault). Throws
    /// <see cref="InvalidDataException"/> for malformed or unsupported files and
    /// <see cref="PackagePasswordException"/> when the file password is missing or wrong.
    /// </summary>
    ConnectionPackage Read(string content, string? packagePassword);
}

public sealed class PackagePasswordException() : Exception("The file password is missing or wrong.");

/// <summary>
/// Everything Doorman stores, for the full backup and the JSON export. Passwords are plain text, in memory only.
/// </summary>
public sealed record FullBackup(
    IReadOnlyList<ConnectionPackageItem> Connections,
    IReadOnlyList<AiClient> Clients,
    IReadOnlyList<SavedQuery> SavedQueries,
    AppSettings Settings,
    DateTimeOffset CreatedAt)
{
    /// <summary>Key of the AI assistant. Goes only into the encrypted full backup, never into the JSON export.</summary>
    public AssistantKey? AssistantKey { get; init; }
}

/// <summary>Writes and reads the full backup file, protected by a password chosen for the file.</summary>
public interface IBackupService
{
    /// <summary>Builds the file content. <paramref name="filePassword"/> has at least 8 characters.</summary>
    string Create(FullBackup backup, string filePassword);

    /// <summary>
    /// Parses the file. Throws <see cref="InvalidDataException"/> for malformed or unsupported files and
    /// <see cref="PackagePasswordException"/> when the file password is wrong.
    /// </summary>
    FullBackup Read(string content, string filePassword);
}

/// <summary>Plain JSON export of the same data, for reading by other tools.</summary>
public interface IJsonExportService
{
    /// <summary>With <paramref name="includePasswords"/> false, passwords are left out.</summary>
    string Export(FullBackup data, bool includePasswords);

    /// <summary>Throws <see cref="InvalidDataException"/> for malformed or unsupported content.</summary>
    FullBackup Read(string content);
}
