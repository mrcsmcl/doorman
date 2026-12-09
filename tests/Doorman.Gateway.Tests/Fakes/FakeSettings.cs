namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Holds one settings value in memory.</summary>
internal sealed class FakeSettings : ISettingsStore
{
    public AppSettings Current { get; set; } = new();

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public AppSettings Load() => Current;

    public void Save(AppSettings settings) => Current = settings;
}
