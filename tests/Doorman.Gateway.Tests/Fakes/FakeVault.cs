namespace Doorman.Gateway.Tests.Fakes;

using System.Text;
using Doorman.Core;

/// <summary>Reversible "encryption" (UTF-8 with a marker) that honors the locked state.</summary>
internal sealed class FakeVault : IVault
{
    private static readonly byte[] Marker = Encoding.UTF8.GetBytes("enc:");

    private VaultState _state = VaultState.Unlocked;

    /// <summary>Raises <see cref="StateChanged"/> when the value changes, like the real vault.</summary>
    public VaultState State
    {
        get => _state;
        set
        {
            if (_state == value)
            {
                return;
            }

            _state = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasMasterPassword => true;

    public bool UnlocksWithWindows => false;

    public event EventHandler? StateChanged;

    public void Initialize(string? masterPassword) => throw new NotSupportedException();

    public bool TryUnlock(string masterPassword) => throw new NotSupportedException();

    public bool TryUnlockWithWindows() => throw new NotSupportedException();

    public bool VerifyMasterPassword(string masterPassword) => throw new NotSupportedException();

    public void Lock() => State = VaultState.Locked;

    public bool SetMasterPassword(string? currentPassword, string newPassword) => throw new NotSupportedException();

    public void SetUnlockWithWindows(bool enabled) => throw new NotSupportedException();

    public byte[] Encrypt(string plaintext)
    {
        if (State != VaultState.Unlocked)
        {
            throw new VaultLockedException();
        }

        return [.. Marker, .. Encoding.UTF8.GetBytes(plaintext)];
    }

    public int DecryptCalls { get; private set; }

    public string Decrypt(byte[] ciphertext)
    {
        DecryptCalls++;
        if (State != VaultState.Unlocked)
        {
            throw new VaultLockedException();
        }

        return Encoding.UTF8.GetString(ciphertext, Marker.Length, ciphertext.Length - Marker.Length);
    }

    public void Erase() => throw new NotSupportedException();
}
