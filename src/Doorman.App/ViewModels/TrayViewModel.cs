using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One connection of the tray's "Conexões" submenu.</summary>
public sealed record TrayConnection(Guid Id, string Name, bool IsActive);

/// <summary>
/// Commands and state of the tray icon. Pause and lock live in <see cref="AppStatusViewModel"/> and are shared with the
/// window. While the vault is locked the connection and pause items are off and "Desbloquear" is shown instead.
/// </summary>
public sealed partial class TrayViewModel : ObservableObject
{
    private readonly IVault _vault;
    private readonly IConnectionRepository _connections;
    private readonly ConnectionActivator _activator;
    private readonly TimeProvider _time;

    public TrayViewModel(
        AppStatusViewModel status,
        IVault vault,
        IConnectionRepository connections,
        ConnectionActivator activator,
        TimeProvider time)
    {
        Status = status;
        _vault = vault;
        _connections = connections;
        _activator = activator;
        _time = time;
        Status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppStatusViewModel.Kind) or nameof(AppStatusViewModel.StatusText))
            {
                Refresh();
            }
        };
        Refresh();
    }

    public AppStatusViewModel Status { get; }

    /// <summary>True while the vault is unlocked: the connection and pause items are available.</summary>
    [ObservableProperty]
    public partial bool IsUnlocked { get; set; }

    /// <summary>True when the vault exists but is locked: shows "Desbloquear".</summary>
    [ObservableProperty]
    public partial bool CanUnlock { get; set; }

    /// <summary>The connections for the submenu, by name, with whether each is active now.</summary>
    public IReadOnlyList<TrayConnection> GetConnections()
    {
        var now = _time.GetUtcNow();
        return _connections.GetAll()
            .Select(profile => new TrayConnection(profile.Id, profile.Name, profile.IsActiveAt(now)))
            .ToList();
    }

    public void Activate(Guid connectionId, ActivationOption option) => _activator.Activate(connectionId, option);

    public void Deactivate(Guid connectionId) => _activator.Deactivate(connectionId);

    [RelayCommand]
    private void Show() => App.Current.ShowWindow();

    [RelayCommand]
    private async Task QuitAsync() => await App.Current.ShutdownAsync();

    private void Refresh()
    {
        IsUnlocked = _vault.State == VaultState.Unlocked;
        CanUnlock = _vault.State == VaultState.Locked;
    }
}
