namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>Thread-safe global pause switch. <see cref="Changed"/> is raised only on a real change.</summary>
public sealed class GatewayControl : IGatewayControl
{
    private readonly object _gate = new();
    private bool _isPaused;

    /// <inheritdoc />
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _isPaused;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public void Pause() => SetPaused(true);

    /// <inheritdoc />
    public void Resume() => SetPaused(false);

    private void SetPaused(bool paused)
    {
        bool changed;
        lock (_gate)
        {
            changed = _isPaused != paused;
            _isPaused = paused;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
