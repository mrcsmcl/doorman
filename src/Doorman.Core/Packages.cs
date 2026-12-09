namespace Doorman.Core;

/// <summary>One connection read from a shared file. <see cref="Password"/> is plain text, in memory only.</summary>
public sealed record ConnectionPackageItem(ConnectionProfile Profile, string? Password);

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
