using Doorman.Core;
using Doorman.Gateway;
using Microsoft.Extensions.Logging;

namespace Doorman.App.Services;

/// <summary>
/// Locks the vault for the interface (buttons, tray, idle, Windows locked), after the Console's open transaction was
/// committed or rolled back. With none open, which is almost always, it locks right away.
/// </summary>
public sealed class VaultLocker
{
    private readonly IVault _vault;
    private readonly ConsoleService _console;
    private readonly ILogger<VaultLocker> _logger;

    public VaultLocker(IVault vault, ConsoleService console, ILogger<VaultLocker> logger)
    {
        _vault = vault;
        _console = console;
        _logger = logger;
    }

    /// <param name="automatic">True: nobody asked for it (idle, Windows locked), so it cannot be cancelled.</param>
    public async Task LockAsync(bool automatic)
    {
        try
        {
            var cause = automatic ? ConsoleTransactionCause.AutomaticVaultLock : ConsoleTransactionCause.VaultLock;
            if (!await _console.LeaveAsync(cause))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            // Locking matters more; the Console rolls back by itself when the vault locks.
            _logger.LogError("Unexpected {ExceptionType} before locking the vault.", ex.GetType().FullName);
        }

        _vault.Lock();
    }
}
