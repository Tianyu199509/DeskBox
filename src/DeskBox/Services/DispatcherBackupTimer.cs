using DeskBox.Contracts;
using Microsoft.UI.Dispatching;

namespace DeskBox.Services;

internal sealed class DispatcherBackupTimer(
    DispatcherQueue dispatcher,
    Func<TimeSpan?>? nextWakeDelayResolver = null) : IBackupTimer
{
    private DispatcherQueueTimer? _timer;
    private bool _started;
    public event Action? Tick;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        ArmNextWake();
    }

    public void RefreshSchedule()
    {
        if (!_started)
        {
            return;
        }

        if (!dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(RefreshSchedule);
            return;
        }

        ArmNextWake();
    }

    private void ArmNextWake()
    {
        if (!_started)
        {
            return;
        }

        if (nextWakeDelayResolver is null)
        {
            if (_timer is null)
            {
                _timer = dispatcher.CreateTimer();
                _timer.Interval = TimeSpan.FromMinutes(1);
                _timer.IsRepeating = true;
                _timer.Tick += OnTick;
                _timer.Start();
            }

            return;
        }

        TimeSpan? nextDelay = nextWakeDelayResolver();
        if (nextDelay is not { } delay)
        {
            _timer?.Stop();
            return;
        }

        _timer ??= CreateOneShotTimer();
        _timer.Stop();
        _timer.Interval = delay < TimeSpan.FromMinutes(1)
            ? TimeSpan.FromMinutes(1)
            : (delay > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : delay);
        _timer.Start();
    }

    private DispatcherQueueTimer CreateOneShotTimer()
    {
        DispatcherQueueTimer timer = dispatcher.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += OnTick;
        return timer;
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        Tick?.Invoke();
        if (_started && nextWakeDelayResolver is not null)
        {
            ArmNextWake();
        }
    }

    public void Stop()
    {
        _started = false;
        if (_timer is null) return;
        _timer.Tick -= OnTick;
        _timer.Stop();
        _timer = null;
    }

    public void Dispose() => Stop();
}
