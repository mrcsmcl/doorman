using Microsoft.UI.Dispatching;

namespace Doorman.App.Services;

/// <summary>
/// Runs an action on the UI thread at most once per interval. Requests that arrive in between are merged into one run.
/// Call <see cref="Schedule"/> from the UI thread only (marshal event handlers first).
/// </summary>
internal sealed class ThrottledAction
{
    private readonly Action _action;
    private readonly TimeSpan _interval;
    private readonly DispatcherQueueTimer _timer;
    private DateTimeOffset _lastRun = DateTimeOffset.MinValue;
    private bool _scheduled;

    public ThrottledAction(DispatcherQueue dispatcher, TimeSpan interval, Action action)
    {
        _action = action;
        _interval = interval;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => Run();
    }

    public void Schedule()
    {
        if (_scheduled)
        {
            return;
        }

        _scheduled = true;
        var wait = _interval - (DateTimeOffset.UtcNow - _lastRun);
        _timer.Interval = wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1);
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _scheduled = false;
    }

    private void Run()
    {
        _scheduled = false;
        _lastRun = DateTimeOffset.UtcNow;
        _action();
    }
}
