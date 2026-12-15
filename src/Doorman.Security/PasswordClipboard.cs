using System.Security.Cryptography;
using System.Text;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>The system clipboard, as "Copiar senha" needs it. The app implements it; tests use a fake.</summary>
public interface ISecretClipboard
{
    /// <summary>Puts text on the clipboard, kept out of the clipboard history and of cloud sync. False when it failed.</summary>
    Task<bool> SetSecretTextAsync(string text);

    /// <summary>The text on the clipboard now; null when there is none or it cannot be read.</summary>
    Task<string?> GetTextAsync();

    /// <summary>Empties the clipboard.</summary>
    Task ClearAsync();
}

/// <summary>
/// "Copiar senha": decrypts a connection's password (of the main user, or of the user for writes), puts it on the
/// clipboard (out of history and cloud sync), records <see cref="AppEventType.PasswordCopied"/> with the connection name
/// (and the user, for the write password), and after <see cref="ClearAfter"/> empties the
/// clipboard only if it still holds the same text. Until then it keeps a SHA-256 of the text, never the text. A new copy
/// replaces the pending clear of the previous one. When the clipboard cannot be read (another program holds it), the
/// check is tried again a few times. The password goes nowhere but the clipboard.
/// </summary>
public sealed class PasswordClipboard : IDisposable
{
    /// <summary>How long the password stays on the clipboard.</summary>
    public static readonly TimeSpan ClearAfter = TimeSpan.FromSeconds(30);

    /// <summary>Reads of the clipboard at the clear time, one <see cref="RetryDelay"/> apart, before giving up.</summary>
    internal const int ReadAttempts = 3;

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly object _sync = new();
    private readonly ISecretClipboard _clipboard;
    private readonly IVault _vault;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _pending;

    public PasswordClipboard(ISecretClipboard clipboard, IVault vault, IEventLog events, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(time);
        _clipboard = clipboard;
        _vault = vault;
        _events = events;
        _time = time;
    }

    /// <summary>The scheduled clear (for tests); completes when it ran, was replaced or was disposed.</summary>
    internal Task PendingClear { get; private set; } = Task.CompletedTask;

    /// <summary>True when the profile has a saved password that "Copiar senha" can copy (no wallet, no Windows login).</summary>
    public static bool CanCopy(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.EncryptedPassword is not null && !profile.UseWallet && !profile.UseWindowsAuthentication;
    }

    /// <summary>
    /// True when the profile has a user for writes with a saved password. It always logs in with user and password,
    /// so the wallet and the Windows login of the main user do not matter.
    /// </summary>
    public static bool CanCopyWrite(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.EncryptedWritePassword is not null && !string.IsNullOrWhiteSpace(profile.WriteUsername);
    }

    /// <summary>
    /// Copies the saved password of <paramref name="profile"/>. Returns false when there is nothing to copy or the
    /// clipboard refused. Throws <see cref="PlaintextAccessDeniedException"/> when <paramref name="grant"/> was already
    /// used, <see cref="VaultLockedException"/> when the vault is locked and
    /// <see cref="CryptographicException"/> when the saved password cannot be decrypted.
    /// </summary>
    public Task<bool> CopyAsync(ConnectionProfile profile, PlaintextGrant grant)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(grant);
        return CanCopy(profile)
            ? CopyAsync(profile.EncryptedPassword!, profile.Name, grant)
            : Task.FromResult(false);
    }

    /// <summary>
    /// Copies the saved password of the user for writes, like <see cref="CopyAsync(ConnectionProfile, PlaintextGrant)"/>.
    /// The event names the connection and that user.
    /// </summary>
    public Task<bool> CopyWriteAsync(ConnectionProfile profile, PlaintextGrant grant)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(grant);
        return CanCopyWrite(profile)
            ? CopyAsync(profile.EncryptedWritePassword!, $"{profile.Name} ({profile.WriteUsername!.Trim()})", grant)
            : Task.FromResult(false);
    }

    private async Task<bool> CopyAsync(byte[] encrypted, string subject, PlaintextGrant grant)
    {
        if (!grant.TryUse())
        {
            throw new PlaintextAccessDeniedException();
        }

        string password = _vault.Decrypt(encrypted);
        byte[] hash = Hash(password);
        if (!await _clipboard.SetSecretTextAsync(password).ConfigureAwait(false))
        {
            return false;
        }

        _events.Add(AppEventType.PasswordCopied, subject);
        ScheduleClear(hash);
        return true;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _pending?.Cancel();
            _pending = null;
        }
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private void ScheduleClear(byte[] hash)
    {
        var next = new CancellationTokenSource();
        lock (_sync)
        {
            _pending?.Cancel();
            _pending = next;
            PendingClear = ClearLaterAsync(hash, next.Token);
        }
    }

    private async Task ClearLaterAsync(byte[] hash, CancellationToken cancellation)
    {
        var wait = ClearAfter;
        for (int attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            try
            {
                await Task.Delay(wait, _time, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A newer copy took over (or the app is closing).
                return;
            }

            // Null: no text now, or the clipboard is held by another program; look again shortly.
            string? current = await _clipboard.GetTextAsync().ConfigureAwait(false);
            if (current is not null)
            {
                if (CryptographicOperations.FixedTimeEquals(Hash(current), hash))
                {
                    await _clipboard.ClearAsync().ConfigureAwait(false);
                }

                return;
            }

            wait = RetryDelay;
        }
    }
}
