using System.Security.Cryptography;
using Doorman.Core;

namespace Doorman.Security.Tests;

public sealed class VaultTests
{
    private const int TestIterations = 1000;

    [Fact]
    public void Initialize_WithPassword_LeavesVaultUnlocked()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);

        vault.Initialize("senha-forte");

        Assert.Equal(VaultState.Unlocked, vault.State);
        Assert.True(vault.HasMasterPassword);
        Assert.False(vault.UnlocksWithWindows);
        Assert.NotNull(store.Current);
    }

    [Fact]
    public void Lock_ChangesStateToLocked()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        vault.Lock();

        Assert.Equal(VaultState.Locked, vault.State);
    }

    [Fact]
    public void TryUnlock_RightPassword_Unlocks()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.Lock();

        Assert.True(vault.TryUnlock("senha-forte"));
        Assert.Equal(VaultState.Unlocked, vault.State);
    }

    [Fact]
    public void TryUnlock_WrongPassword_ReturnsFalseAndStaysLocked()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.Lock();

        Assert.False(vault.TryUnlock("senha-errada"));
        Assert.Equal(VaultState.Locked, vault.State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("Ação ção 日本")]
    public void EncryptDecrypt_RoundTrips(string plaintext)
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        byte[] ciphertext = vault.Encrypt(plaintext);

        Assert.Equal(plaintext, vault.Decrypt(ciphertext));
    }

    [Fact]
    public void Encrypt_SameTextTwice_ProducesDifferentCiphertexts()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        byte[] first = vault.Encrypt("segredo");
        byte[] second = vault.Encrypt("segredo");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Decrypt_TamperedByte_ThrowsCryptographicException()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        byte[] tampered = vault.Encrypt("segredo");
        tampered[^1] ^= 0x01;

        Assert.ThrowsAny<CryptographicException>(() => vault.Decrypt(tampered));
    }

    [Fact]
    public void Decrypt_UnknownVersion_ThrowsCryptographicException()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        byte[] data = vault.Encrypt("segredo");
        data[0] = 0x02;

        Assert.Throws<CryptographicException>(() => vault.Decrypt(data));
    }

    [Fact]
    public void Decrypt_TooShort_ThrowsCryptographicException()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        Assert.Throws<CryptographicException>(() => vault.Decrypt(new byte[10]));
    }

    [Fact]
    public void Decrypt_WhenLocked_ThrowsVaultLockedException()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        byte[] ciphertext = vault.Encrypt("segredo");
        vault.Lock();

        Assert.Throws<VaultLockedException>(() => vault.Decrypt(ciphertext));
    }

    [Fact]
    public void Encrypt_WhenNotInitialized_ThrowsInvalidOperationException()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);

        Assert.Equal(VaultState.NotInitialized, vault.State);
        Assert.Throws<InvalidOperationException>(() => vault.Encrypt("segredo"));
    }

    [Fact]
    public void NewInstanceOverSameStore_StartsLockedAndUnlocksWithPassword()
    {
        var store = new InMemoryVaultKeyStore();
        var first = new Vault(store, iterations: TestIterations);
        first.Initialize("senha-forte");
        byte[] ciphertext = first.Encrypt("segredo");

        var second = new Vault(store, iterations: TestIterations);

        Assert.Equal(VaultState.Locked, second.State);
        Assert.True(second.TryUnlock("senha-forte"));
        Assert.Equal("segredo", second.Decrypt(ciphertext));
    }

    [Fact]
    public void InitializeWithoutPassword_UnlocksWithWindowsInFreshInstance()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);

        vault.Initialize(null);

        Assert.Equal(VaultState.Unlocked, vault.State);
        Assert.False(vault.HasMasterPassword);
        Assert.True(vault.UnlocksWithWindows);

        var fresh = new Vault(store, iterations: TestIterations);
        Assert.False(fresh.TryUnlock("x"));
        Assert.Equal(VaultState.Locked, fresh.State);
        Assert.True(fresh.TryUnlockWithWindows());
        Assert.Equal(VaultState.Unlocked, fresh.State);
    }

    [Fact]
    public void SetMasterPassword_WrongCurrentPassword_ReturnsFalseAndChangesNothing()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);
        vault.Initialize("senha-antiga");
        byte[] wrappedBefore = store.Current!.PasswordWrappedKey!.ToArray();
        byte[] saltBefore = store.Current.Salt.ToArray();

        bool changed = vault.SetMasterPassword("senha-errada", "senha-nova");

        Assert.False(changed);
        Assert.Equal(wrappedBefore, store.Current.PasswordWrappedKey);
        Assert.Equal(saltBefore, store.Current.Salt);
        vault.Lock();
        Assert.True(vault.TryUnlock("senha-antiga"));
        Assert.False(vault.TryUnlock("senha-nova"));
    }

    [Fact]
    public void SetMasterPassword_RightCurrentPassword_NewPasswordWorksAndOldFails()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);
        vault.Initialize("senha-antiga");

        bool changed = vault.SetMasterPassword("senha-antiga", "senha-nova");

        Assert.True(changed);
        vault.Lock();
        Assert.False(vault.TryUnlock("senha-antiga"));
        Assert.True(vault.TryUnlock("senha-nova"));
    }

    [Fact]
    public void SetMasterPassword_DataEncryptedBefore_StillDecrypts()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-antiga");
        byte[] ciphertext = vault.Encrypt("Ação ção 日本");

        vault.SetMasterPassword("senha-antiga", "senha-nova");

        Assert.Equal("Ação ção 日本", vault.Decrypt(ciphertext));
    }

    [Fact]
    public void SetUnlockWithWindows_DisableWithoutPassword_Throws()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize(null);

        Assert.Throws<InvalidOperationException>(() => vault.SetUnlockWithWindows(false));
        Assert.True(vault.UnlocksWithWindows);
    }

    [Fact]
    public void SetUnlockWithWindows_EnabledWithPassword_FreshInstanceUnlocksWithWindows()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);
        vault.Initialize("senha-forte");

        vault.SetUnlockWithWindows(true);

        Assert.True(vault.UnlocksWithWindows);
        var fresh = new Vault(store, iterations: TestIterations);
        Assert.True(fresh.TryUnlockWithWindows());
    }

    [Fact]
    public void SetUnlockWithWindows_Disabled_FreshInstanceCannotUnlockWithWindows()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.SetUnlockWithWindows(true);

        vault.SetUnlockWithWindows(false);

        Assert.False(vault.UnlocksWithWindows);
        var fresh = new Vault(store, iterations: TestIterations);
        Assert.False(fresh.TryUnlockWithWindows());
        Assert.True(fresh.TryUnlock("senha-forte"));
    }

    [Fact]
    public void Erase_ResetsToNotInitializedAndEmptiesStore()
    {
        var store = new InMemoryVaultKeyStore();
        var vault = new Vault(store, iterations: TestIterations);
        vault.Initialize("senha-forte");

        vault.Erase();

        Assert.Equal(VaultState.NotInitialized, vault.State);
        Assert.Null(store.Current);
        Assert.Equal(VaultState.NotInitialized, new Vault(store, iterations: TestIterations).State);
    }

    [Fact]
    public void Initialize_WhenAlreadyInitialized_Throws()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        Assert.Throws<InvalidOperationException>(() => vault.Initialize("outra"));
    }

    [Fact]
    public void Initialize_UsesTimeProviderForCreatedAt()
    {
        var store = new InMemoryVaultKeyStore();
        var when = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var vault = new Vault(store, new FixedTimeProvider(when), TestIterations);

        vault.Initialize("senha-forte");

        Assert.Equal(when, store.Current!.CreatedAt);
    }

    [Fact]
    public void StateChanged_RaisedOnUnlockAndLock_NotOnFailedUnlock()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.Lock();
        int raised = 0;
        vault.StateChanged += (_, _) => raised++;

        Assert.False(vault.TryUnlock("senha-errada"));
        Assert.Equal(0, raised);

        Assert.True(vault.TryUnlock("senha-forte"));
        Assert.Equal(1, raised);

        vault.Lock();
        Assert.Equal(2, raised);
    }

    [Fact]
    public void StateChanged_NotRaisedWhenLockingAlreadyLocked()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.Lock();
        int raised = 0;
        vault.StateChanged += (_, _) => raised++;

        vault.Lock();

        Assert.Equal(0, raised);
    }

    [Fact]
    public void VerifyMasterPassword_RightPassword_ReturnsTrue_WhenUnlockedOrLocked()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        Assert.True(vault.VerifyMasterPassword("senha-forte"));

        vault.Lock();
        Assert.True(vault.VerifyMasterPassword("senha-forte"));
    }

    [Fact]
    public void VerifyMasterPassword_WrongPassword_ReturnsFalse()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");

        Assert.False(vault.VerifyMasterPassword("senha-errada"));
        Assert.False(vault.VerifyMasterPassword(""));
    }

    [Fact]
    public void VerifyMasterPassword_DoesNotChangeState()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        vault.Lock();
        int raised = 0;
        vault.StateChanged += (_, _) => raised++;

        Assert.True(vault.VerifyMasterPassword("senha-forte"));
        Assert.False(vault.VerifyMasterPassword("senha-errada"));

        Assert.Equal(VaultState.Locked, vault.State);
        Assert.Equal(0, raised);
        Assert.Throws<VaultLockedException>(() => vault.Encrypt("segredo"));

        Assert.True(vault.TryUnlock("senha-forte"));
        Assert.True(vault.VerifyMasterPassword("senha-forte"));
        Assert.Equal(VaultState.Unlocked, vault.State);
    }

    [Fact]
    public void VerifyMasterPassword_WithoutMasterPassword_ReturnsFalse()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize(null);

        Assert.False(vault.HasMasterPassword);
        Assert.False(vault.VerifyMasterPassword("qualquer"));
        Assert.False(vault.VerifyMasterPassword(""));
    }

    [Fact]
    public void VerifyMasterPassword_NotInitialized_ReturnsFalse()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);

        Assert.False(vault.VerifyMasterPassword("senha-forte"));
        Assert.Equal(VaultState.NotInitialized, vault.State);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
