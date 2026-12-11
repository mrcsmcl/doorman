using System.Security.Cryptography;
using System.Text;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>
/// Envelope-encryption vault (docs/PLAN.md section 4). A random 256-bit data key (DEK) encrypts
/// secrets with AES-256-GCM; the DEK is wrapped by the master password (PBKDF2-SHA256 key-encryption
/// key) and/or by Windows DPAPI (CurrentUser). Thread-safe: every operation runs under one lock, and
/// <see cref="StateChanged"/> is raised outside it.
/// </summary>
public sealed class Vault : IVault
{
    private const int KeySize = 32;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const byte FormatVersion = 0x01;
    private const int MinimumCiphertextSize = 1 + NonceSize + TagSize;

    private static readonly byte[] WindowsEntropy = Encoding.UTF8.GetBytes("Doorman.Vault.v1");

    private readonly object _sync = new();
    private readonly IVaultKeyStore _keyStore;
    private readonly TimeProvider _timeProvider;
    private readonly int _iterations;
    private VaultKeyMaterial? _material;
    private byte[]? _dataKey;
    private VaultState _state;

    /// <summary>Opens the vault over <paramref name="keyStore"/>: NotInitialized when no key material exists, otherwise Locked.</summary>
    /// <param name="keyStore">Persistence for the key material.</param>
    /// <param name="timeProvider">Clock used for <see cref="VaultKeyMaterial.CreatedAt"/>; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="iterations">PBKDF2 iterations used when a master password is set.</param>
    public Vault(IVaultKeyStore keyStore, TimeProvider? timeProvider = null, int iterations = 600_000)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);

        _keyStore = keyStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _iterations = iterations;
        _material = keyStore.Load();
        _state = _material is null ? VaultState.NotInitialized : VaultState.Locked;
    }

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    /// <inheritdoc />
    public VaultState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <inheritdoc />
    public bool HasMasterPassword
    {
        get
        {
            lock (_sync)
            {
                return _material?.PasswordWrappedKey is not null;
            }
        }
    }

    /// <inheritdoc />
    public bool UnlocksWithWindows
    {
        get
        {
            lock (_sync)
            {
                return _material?.WindowsWrappedKey is not null;
            }
        }
    }

    /// <inheritdoc />
    public void Initialize(string? masterPassword)
    {
        lock (_sync)
        {
            if (_state != VaultState.NotInitialized)
            {
                throw new InvalidOperationException("The vault is already initialized.");
            }

            byte[] dataKey = RandomNumberGenerator.GetBytes(KeySize);
            try
            {
                byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
                DateTimeOffset createdAt = _timeProvider.GetUtcNow();
                VaultKeyMaterial material = masterPassword is null
                    ? new VaultKeyMaterial
                    {
                        Salt = salt,
                        Iterations = _iterations,
                        WindowsWrappedKey = ProtectForWindows(dataKey),
                        CreatedAt = createdAt,
                    }
                    : new VaultKeyMaterial
                    {
                        Salt = salt,
                        Iterations = _iterations,
                        PasswordWrappedKey = WrapWithPassword(dataKey, masterPassword, salt, _iterations),
                        CreatedAt = createdAt,
                    };

                _keyStore.Save(material);
                _material = material;
                _dataKey = dataKey;
                _state = VaultState.Unlocked;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(dataKey);
                throw;
            }
        }

        RaiseStateChanged();
    }

    /// <inheritdoc />
    public bool TryUnlock(string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);

        bool unlocked;
        bool changed = false;
        lock (_sync)
        {
            byte[]? dataKey = _material is null ? null : UnwrapWithPassword(_material, masterPassword);
            unlocked = dataKey is not null;
            if (dataKey is not null)
            {
                changed = AdoptDataKey(dataKey);
            }
        }

        if (changed)
        {
            RaiseStateChanged();
        }

        return unlocked;
    }

    /// <inheritdoc />
    public bool TryUnlockWithWindows()
    {
        bool unlocked;
        bool changed = false;
        lock (_sync)
        {
            byte[]? dataKey = _material is null ? null : UnwrapWithWindows(_material);
            unlocked = dataKey is not null;
            if (dataKey is not null)
            {
                changed = AdoptDataKey(dataKey);
            }
        }

        if (changed)
        {
            RaiseStateChanged();
        }

        return unlocked;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Unwraps the password-wrapped data key: AES-GCM authenticates the key derived from the password, so a wrong
    /// password fails without any password comparison. The key is zeroed at once and the state never changes.
    /// </remarks>
    public bool VerifyMasterPassword(string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);

        lock (_sync)
        {
            byte[]? dataKey = _material is null ? null : UnwrapWithPassword(_material, masterPassword);
            if (dataKey is null)
            {
                return false;
            }

            CryptographicOperations.ZeroMemory(dataKey);
            return true;
        }
    }

    /// <inheritdoc />
    public void Lock()
    {
        bool changed = false;
        lock (_sync)
        {
            if (_state != VaultState.Unlocked)
            {
                return;
            }

            ForgetDataKey();
            _state = VaultState.Locked;
            changed = true;
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    /// <inheritdoc />
    public bool SetMasterPassword(string? currentPassword, string newPassword)
    {
        ArgumentNullException.ThrowIfNull(newPassword);

        lock (_sync)
        {
            byte[] dataKey = RequireDataKey();
            VaultKeyMaterial current = _material!;

            if (current.PasswordWrappedKey is not null)
            {
                if (currentPassword is null)
                {
                    return false;
                }

                byte[]? verified = UnwrapWithPassword(current, currentPassword);
                if (verified is null)
                {
                    return false;
                }

                bool matches = CryptographicOperations.FixedTimeEquals(verified, dataKey);
                CryptographicOperations.ZeroMemory(verified);
                if (!matches)
                {
                    return false;
                }
            }

            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            VaultKeyMaterial updated = current with
            {
                Salt = salt,
                Iterations = _iterations,
                PasswordWrappedKey = WrapWithPassword(dataKey, newPassword, salt, _iterations),
            };

            _keyStore.Save(updated);
            _material = updated;
            return true;
        }
    }

    /// <inheritdoc />
    public void SetUnlockWithWindows(bool enabled)
    {
        lock (_sync)
        {
            byte[] dataKey = RequireDataKey();
            VaultKeyMaterial current = _material!;

            if (!enabled && current.PasswordWrappedKey is null)
            {
                throw new InvalidOperationException(
                    "A master password is required before unlocking with Windows can be disabled.");
            }

            byte[]? windowsWrappedKey = enabled ? ProtectForWindows(dataKey) : null;
            VaultKeyMaterial updated = current with { WindowsWrappedKey = windowsWrappedKey };

            _keyStore.Save(updated);
            _material = updated;
        }
    }

    /// <inheritdoc />
    public byte[] Encrypt(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        lock (_sync)
        {
            byte[] dataKey = RequireDataKey();
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                return Seal(dataKey, plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
    }

    /// <inheritdoc />
    public string Decrypt(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);

        lock (_sync)
        {
            byte[] dataKey = RequireDataKey();
            byte[] plainBytes = Open(dataKey, ciphertext);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
    }

    /// <inheritdoc />
    public void Erase()
    {
        bool changed;
        lock (_sync)
        {
            _keyStore.Delete();
            changed = _state != VaultState.NotInitialized;
            ForgetDataKey();
            _material = null;
            _state = VaultState.NotInitialized;
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Returns the data key when Unlocked; throws otherwise. Must be called under the lock.</summary>
    private byte[] RequireDataKey()
    {
        return _state switch
        {
            VaultState.Unlocked => _dataKey!,
            VaultState.Locked => throw new VaultLockedException(),
            _ => throw new InvalidOperationException("The vault is not initialized."),
        };
    }

    /// <summary>
    /// Makes <paramref name="dataKey"/> the active key and moves to Unlocked. Takes ownership of the array.
    /// Returns true when the state changed. Must be called under the lock.
    /// </summary>
    private bool AdoptDataKey(byte[] dataKey)
    {
        if (_state == VaultState.Unlocked)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            return false;
        }

        _dataKey = dataKey;
        _state = VaultState.Unlocked;
        return true;
    }

    private void ForgetDataKey()
    {
        if (_dataKey is not null)
        {
            CryptographicOperations.ZeroMemory(_dataKey);
            _dataKey = null;
        }
    }

    private static byte[] ProtectForWindows(byte[] dataKey) =>
        ProtectedData.Protect(dataKey, WindowsEntropy, DataProtectionScope.CurrentUser);

    /// <summary>Returns the data key unwrapped with the password, or null when the password is wrong.</summary>
    private static byte[]? UnwrapWithPassword(VaultKeyMaterial material, string password)
    {
        if (material.PasswordWrappedKey is null)
        {
            return null;
        }

        byte[] kek = DeriveKek(password, material.Salt, material.Iterations);
        try
        {
            byte[] dataKey = Open(kek, material.PasswordWrappedKey);
            if (dataKey.Length == KeySize)
            {
                return dataKey;
            }

            CryptographicOperations.ZeroMemory(dataKey);
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>Returns the data key unprotected by DPAPI, or null when it cannot be unprotected.</summary>
    private static byte[]? UnwrapWithWindows(VaultKeyMaterial material)
    {
        if (material.WindowsWrappedKey is null)
        {
            return null;
        }

        try
        {
            byte[] dataKey = ProtectedData.Unprotect(
                material.WindowsWrappedKey, WindowsEntropy, DataProtectionScope.CurrentUser);
            if (dataKey.Length == KeySize)
            {
                return dataKey;
            }

            CryptographicOperations.ZeroMemory(dataKey);
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[] WrapWithPassword(byte[] dataKey, string password, byte[] salt, int iterations)
    {
        byte[] kek = DeriveKek(password, salt, iterations);
        try
        {
            return Seal(kek, dataKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static byte[] DeriveKek(string password, byte[] salt, int iterations)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>Encrypts with AES-256-GCM into the layout [version][nonce][ciphertext][tag].</summary>
    private static byte[] Seal(byte[] key, ReadOnlySpan<byte> plaintext)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] blob = new byte[1 + NonceSize + plaintext.Length + TagSize];
        blob[0] = FormatVersion;
        nonce.CopyTo(blob, 1);

        int cipherOffset = 1 + NonceSize;
        int tagOffset = cipherOffset + plaintext.Length;
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, blob.AsSpan(cipherOffset, plaintext.Length), blob.AsSpan(tagOffset, TagSize));
        return blob;
    }

    /// <summary>Decrypts the layout produced by <see cref="Seal"/>. Throws <see cref="CryptographicException"/> on any failure.</summary>
    private static byte[] Open(byte[] key, byte[] blob)
    {
        if (blob.Length < MinimumCiphertextSize)
        {
            throw new CryptographicException("The encrypted data is too short.");
        }

        if (blob[0] != FormatVersion)
        {
            throw new CryptographicException("Unsupported encrypted data version.");
        }

        int cipherLength = blob.Length - MinimumCiphertextSize;
        ReadOnlySpan<byte> nonce = blob.AsSpan(1, NonceSize);
        ReadOnlySpan<byte> ciphertext = blob.AsSpan(1 + NonceSize, cipherLength);
        ReadOnlySpan<byte> tag = blob.AsSpan(1 + NonceSize + cipherLength, TagSize);
        byte[] plaintext = new byte[cipherLength];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }
}
