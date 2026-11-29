using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Leading-edge throttle: runs the action immediately when at least
/// <see cref="_interval"/> has passed since the previous run, otherwise
/// schedules a single trailing run. Unlike a debounce this keeps firing
/// WHILE the user is still dragging the colour picker, which is what makes
/// the keyboard update live (TUXEDO Control Center behaviour).
/// <para>
/// The bool threaded through <see cref="Notify"/> records whether ANY pending
/// save asked for a lighting re-apply ("Command=apply" in state.ini). Only
/// lighting UI changes may re-send the keyboard colour state; fan/charge/
/// profile/app-settings saves persist without it. Coalesced saves OR the flag
/// so a mixed burst still applies.
/// </para>
/// </summary>
public sealed class Throttle
{
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly TimeSpan _interval;
    private readonly Action<bool> _action;

    private DispatcherQueueTimer? _timer;
    private DateTimeOffset _lastRun = DateTimeOffset.MinValue;
    private bool _pendingApplyLighting;

    public Throttle(DispatcherQueue dispatcherQueue, TimeSpan interval, Action<bool> action)
    {
        _dispatcherQueue = dispatcherQueue;
        _interval = interval;
        _action = action;
    }

    public void Notify(bool applyLighting = true)
    {
        _pendingApplyLighting |= applyLighting;

        var now = DateTimeOffset.UtcNow;
        var sinceLast = now - _lastRun;

        if (sinceLast >= _interval)
        {
            var apply = _pendingApplyLighting;
            _pendingApplyLighting = false;
            _lastRun = now;
            _action(apply);
            return;
        }

        // Schedule (or keep) exactly one trailing run.
        _timer ??= _dispatcherQueue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = _interval - sinceLast;
        _timer.Tick += Timer_Tick;
        _timer.Start();
    }

    private void Timer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        sender.Tick -= Timer_Tick;
        _timer = null;

        var apply = _pendingApplyLighting;
        _pendingApplyLighting = false;
        _lastRun = DateTimeOffset.UtcNow;
        _action(apply);
    }
}
