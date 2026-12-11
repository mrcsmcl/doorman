namespace Doorman.Core;

public enum VaultState
{
    NotInitialized,
    Locked,
    Unlocked,
}

/// <summary>Persisted key material. The data key itself is never stored in plain form.</summary>
public sealed record VaultKeyMaterial
{
    public required byte[] Salt { get; init; }
    public int Iterations { get; init; }

    /// <summary>Data key encrypted with the key derived from the master password. Null when there is no master password.</summary>
    public byte[]? PasswordWrappedKey { get; init; }

    /// <summary>Data key protected by Windows DPAPI (CurrentUser). Null when unlocking with Windows is off.</summary>
    public byte[]? WindowsWrappedKey { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

public interface IVaultKeyStore
{
    VaultKeyMaterial? Load();
    void Save(VaultKeyMaterial material);
    void Delete();
}

/// <summary>
/// Envelope encryption (docs/PLAN.md section 4). A random 256-bit data key encrypts secrets with
/// AES-256-GCM; the data key is wrapped by the master password (PBKDF2-SHA256) and/or by Windows DPAPI.
/// Thread-safe.
/// </summary>
public interface IVault
{
    VaultState State { get; }
    bool HasMasterPassword { get; }

    /// <summary>True when a DPAPI-wrapped key exists, so the vault opens without the master password.</summary>
    bool UnlocksWithWindows { get; }

    event EventHandler? StateChanged;

    /// <summary>
    /// Creates the vault (only when <see cref="VaultState.NotInitialized"/>). With a password, wraps the
    /// data key with it; with null, wraps it with Windows only. Leaves the vault unlocked.
    /// </summary>
    void Initialize(string? masterPassword);

    /// <summary>False when the password is wrong or there is no master password.</summary>
    bool TryUnlock(string masterPassword);

    /// <summary>False when there is no DPAPI-wrapped key or Windows cannot unwrap it.</summary>
    bool TryUnlockWithWindows();

    /// <summary>
    /// True when <paramref name="masterPassword"/> is the current master password. Works in any state with key
    /// material, changes nothing (the vault stays locked or unlocked as it was) and is false when there is no
    /// master password.
    /// </summary>
    bool VerifyMasterPassword(string masterPassword);

    /// <summary>Forgets the data key from memory.</summary>
    void Lock();

    /// <summary>
    /// Requires Unlocked. Creates or replaces the master password. When one already exists,
    /// <paramref name="currentPassword"/> must match, otherwise returns false and changes nothing.
    /// </summary>
    bool SetMasterPassword(string? currentPassword, string newPassword);

    /// <summary>
    /// Requires Unlocked. Adds or removes the DPAPI-wrapped key. Disabling requires a master password
    /// (throws <see cref="InvalidOperationException"/> otherwise: the vault would have no protection left).
    /// </summary>
    void SetUnlockWithWindows(bool enabled);

    /// <summary>Requires Unlocked; throws <see cref="VaultLockedException"/> otherwise.</summary>
    byte[] Encrypt(string plaintext);

    /// <summary>Requires Unlocked. Throws <see cref="System.Security.Cryptography.CryptographicException"/> for tampered data.</summary>
    string Decrypt(byte[] ciphertext);

    /// <summary>Deletes the key material. State becomes NotInitialized. Encrypted data becomes unreadable.</summary>
    void Erase();
}

public sealed class VaultLockedException() : InvalidOperationException("The vault is locked.");
