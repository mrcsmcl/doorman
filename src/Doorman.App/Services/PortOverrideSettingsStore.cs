using Doorman.Core;

namespace Doorman.App.Services;

/// <summary>
/// "--port": everyone sees the override as the MCP port, but saving keeps the stored port unless the user
/// actually picked a different one.
/// </summary>
internal sealed class PortOverrideSettingsStore(ISettingsStore inner, int port) : ISettingsStore
{
    public event EventHandler? Changed
    {
        add => inner.Changed += value;
        remove => inner.Changed -= value;
    }

    public AppSettings Load() => inner.Load() with { Port = port };

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        inner.Save(settings.Port == port ? settings with { Port = inner.Load().Port } : settings);
    }
}
