using Doorman.Core;

namespace Doorman.Security;

/// <summary>
/// Proof that the person re-authenticated just now, required to take a password out of the vault in plain text
/// (JSON export with passwords, "Copiar senha"). Only <see cref="PlaintextAccessGuard"/> issues one, and it opens
/// exactly one operation. It holds no secret.
/// </summary>
public sealed class PlaintextGrant
{
    private int _used;

    internal PlaintextGrant()
    {
    }

    /// <summary>True the first time only.</summary>
    internal bool TryUse() => Interlocked.Exchange(ref _used, 1) == 0;
}

/// <summary>
/// Re-authentication before a password leaves the vault in plain text. Only the person, through the interface, can
/// obtain a <see cref="PlaintextGrant"/>: no MCP tool, command-line flag or argument reaches this class.
/// With a master password, nothing but that password opens it. Without one (the vault opens with Windows), a
/// confirmation is all there is, which is a weak lock: the screens say so.
/// </summary>
public sealed class PlaintextAccessGuard
{
    private readonly IVault _vault;

    public PlaintextAccessGuard(IVault vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        _vault = vault;
    }

    /// <summary>True when the vault has a master password, so it must be typed again.</summary>
    public bool RequiresMasterPassword => _vault.HasMasterPassword;

    /// <summary>
    /// A grant when <paramref name="masterPassword"/> is the current master password; null when it is wrong or the vault
    /// has none. Runs the key derivation (about half a second): call it off the UI thread.
    /// </summary>
    public PlaintextGrant? WithMasterPassword(string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);
        return _vault.HasMasterPassword && masterPassword.Length > 0 && _vault.VerifyMasterPassword(masterPassword)
            ? new PlaintextGrant()
            : null;
    }

    /// <summary>
    /// Vault without a master password only: a grant when the person typed <paramref name="expectedWord"/> exactly
    /// (surrounding spaces ignored). Null otherwise, and always null when the vault has a master password.
    /// </summary>
    public PlaintextGrant? WithTypedConfirmation(string typed, string expectedWord)
    {
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedWord);
        return !_vault.HasMasterPassword && string.Equals(typed.Trim(), expectedWord.Trim(), StringComparison.Ordinal)
            ? new PlaintextGrant()
            : null;
    }

    /// <summary>
    /// Vault without a master password only: a grant when the person said yes. Always null when the vault has a master
    /// password (then only <see cref="WithMasterPassword"/> opens).
    /// </summary>
    public PlaintextGrant? WithConfirmation(bool confirmed) =>
        confirmed && !_vault.HasMasterPassword ? new PlaintextGrant() : null;
}

/// <summary>A plain-text operation was attempted without a valid (unused) <see cref="PlaintextGrant"/>.</summary>
public sealed class PlaintextAccessDeniedException()
    : UnauthorizedAccessException("Passwords in plain text need the master password (or the confirmation) first.");
