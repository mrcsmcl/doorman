using System.Runtime.InteropServices;
using Doorman.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Doorman.App.Services;

/// <summary>
/// Locks the vault after N minutes without keyboard/mouse input on Windows, and when Windows itself is
/// locked (Win+L). Both apply only when the vault needs the master password to open: without it,
/// locking would be undone by the next automatic unlock.
/// </summary>
internal sealed partial class IdleLockMonitor : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private readonly IVault _vault;
    private readonly VaultLocker _locker;
    private readonly ISettingsStore _settings;
    private readonly ILogger<IdleLockMonitor> _logger;
    private Timer? _timer;

    public IdleLockMonitor(IVault vault, VaultLocker locker, ISettingsStore settings, ILogger<IdleLockMonitor> logger)
    {
        _vault = vault;
        _locker = locker;
        _settings = settings;
        _logger = logger;
    }

    public void Start()
    {
        _timer ??= new Timer(_ => CheckIdle(), null, CheckInterval, CheckInterval);
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _timer?.Dispose();
        _timer = null;
    }

    private bool LockingApplies => _vault.State == VaultState.Unlocked && !_vault.UnlocksWithWindows;

    private void CheckIdle()
    {
        try
        {
            var minutes = _settings.Load().AutoLockMinutes;
            if (minutes <= 0 || !LockingApplies)
            {
                return;
            }

            if (GetIdleTime() >= TimeSpan.FromMinutes(minutes))
            {
                _logger.LogInformation("Locking the vault after {Minutes} idle minutes", minutes);
                _ = _locker.LockAsync(automatic: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Idle check failed");
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock && _settings.Load().LockWithWindows && LockingApplies)
        {
            _logger.LogInformation("Locking the vault because Windows was locked");
            _ = _locker.LockAsync(automatic: true);
        }
    }

    private static TimeSpan GetIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }

        var idleMilliseconds = unchecked((uint)Environment.TickCount - info.Time);
        return TimeSpan.FromMilliseconds(idleMilliseconds);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);
}
