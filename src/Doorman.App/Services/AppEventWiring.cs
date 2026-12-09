using Doorman.Core;

namespace Doorman.App.Services;

/// <summary>
/// Records what the app itself does in the event log (screen Histórico, tab Eventos): vault state,
/// pause/resume and MCP server state. Actions taken on screens are recorded by their view models.
/// </summary>
internal sealed class AppEventWiring : IDisposable
{
    private readonly IVault _vault;
    private readonly IGatewayControl _control;
    private readonly IMcpServer _server;
    private readonly IEventLog _events;
    private VaultState _lastVaultState;
    private bool _lastServerRunning;

    public AppEventWiring(IVault vault, IGatewayControl control, IMcpServer server, IEventLog events)
    {
        _vault = vault;
        _control = control;
        _server = server;
        _events = events;
    }

    public void Start()
    {
        _lastVaultState = _vault.State;
        _lastServerRunning = _server.IsRunning;
        _vault.StateChanged += OnVaultStateChanged;
        _control.Changed += OnControlChanged;
        _server.StateChanged += OnServerStateChanged;
    }

    public void Dispose()
    {
        _vault.StateChanged -= OnVaultStateChanged;
        _control.Changed -= OnControlChanged;
        _server.StateChanged -= OnServerStateChanged;
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        var state = _vault.State;
        var type = (_lastVaultState, state) switch
        {
            (VaultState.NotInitialized, VaultState.Unlocked) => AppEventType.VaultCreated,
            (_, VaultState.Unlocked) => AppEventType.VaultUnlocked,
            (VaultState.Unlocked, VaultState.Locked) => AppEventType.VaultLocked,
            (_, VaultState.NotInitialized) => AppEventType.VaultErased,
            _ => (AppEventType?)null,
        };
        _lastVaultState = state;
        if (type is { } value)
        {
            _events.Add(value);
        }
    }

    private void OnControlChanged(object? sender, EventArgs e) =>
        _events.Add(_control.IsPaused ? AppEventType.Paused : AppEventType.Resumed);

    private void OnServerStateChanged(object? sender, EventArgs e)
    {
        var running = _server.IsRunning;
        if (running && !_lastServerRunning)
        {
            _events.Add(AppEventType.ServerStarted, _server.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else if (!running && _server.LastError is not null)
        {
            _events.Add(AppEventType.ServerFailed, _server.LastError);
        }
        else if (!running && _lastServerRunning)
        {
            _events.Add(AppEventType.ServerStopped);
        }

        _lastServerRunning = running;
    }
}
