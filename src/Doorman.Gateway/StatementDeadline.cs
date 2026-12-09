namespace Doorman.Gateway;

/// <summary>
/// The statement timeout of one provider call: cancels <c>target</c> once the window elapses, unless suspended.
/// A write preview suspends it while the user decides (the wait is bounded by the approval's own expiry and by the
/// caller's cancellation, never by the connection timeout) and resumes it for the commit. The decision between
/// "elapsed" and "suspended" is taken under one lock, so a timer that fires just as the wait begins cannot
/// cancel the call during the wait. Measured with the injected <see cref="TimeProvider"/>.
/// </summary>
internal sealed class StatementDeadline : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly TimeSpan _window;
    private readonly CancellationTokenSource _target;
    private CancellationTokenSource? _timer;
    private CancellationTokenRegistration _registration;
    private bool _suspended;
    private bool _disposed;
    private volatile bool _timedOut;

    /// <summary>Starts the clock right away.</summary>
    public StatementDeadline(TimeProvider clock, TimeSpan window, CancellationTokenSource target)
    {
        _clock = clock;
        _window = window;
        _target = target;
        Arm();
    }

    /// <summary>True once the window elapsed while the deadline was running (never during a suspension).</summary>
    public bool TimedOut => _timedOut;

    /// <summary>Stops the clock. False when the window had already elapsed: the target is cancelled or about to be.</summary>
    public bool Suspend()
    {
        CancellationTokenSource? timer;
        CancellationTokenRegistration registration;
        lock (_gate)
        {
            if (_timedOut)
            {
                return false;
            }

            _suspended = true;
            timer = _timer;
            registration = _registration;
            _timer = null;
            _registration = default;
        }

        // Outside the lock: disposing a registration waits for a running callback, which needs the lock.
        registration.Dispose();
        timer?.Dispose();
        return true;
    }

    /// <summary>Restarts the clock with a fresh window (covers the commit).</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _suspended = false;
        }

        Arm();
    }

    public void Dispose()
    {
        CancellationTokenSource? timer;
        CancellationTokenRegistration registration;
        lock (_gate)
        {
            _disposed = true;
            timer = _timer;
            registration = _registration;
            _timer = null;
            _registration = default;
        }

        registration.Dispose();
        timer?.Dispose();
    }

    private void Arm()
    {
        lock (_gate)
        {
            if (_disposed || _timedOut || _suspended)
            {
                return;
            }

            _timer = new CancellationTokenSource(_window, _clock);
            _registration = _timer.Token.Register(OnElapsed);
        }
    }

    private void OnElapsed()
    {
        lock (_gate)
        {
            if (_disposed || _suspended || _timedOut)
            {
                return;
            }

            _timedOut = true;
        }

        try
        {
            _target.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The call already ended and released its token source.
        }
    }
}
