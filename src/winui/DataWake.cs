namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private AutoResetEvent? dataWake;
    private RegisteredWaitHandle? dataWakeWait;
    private int dataWakeQueued;

    /// <summary>
    /// Runs a refresh tick as soon as the collector publishes a sample, instead of at the next poll of the timer. The poll
    /// (at most 250 ms apart) still runs, so a library without the wake event, a minimized window and a paused monitor behave as before.
    /// </summary>
    private void StartDataWake()
    {
        var wake = new AutoResetEvent(false);
        if (!model.SetWakeEvent(wake)) { wake.Dispose(); return; }
        dataWake = wake;
        dataWakeWait = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => {
            if (Interlocked.Exchange(ref dataWakeQueued, 1) == 1) return;
            if (!DispatcherQueue.TryEnqueue(() => {
                Volatile.Write(ref dataWakeQueued, 0);
                if (dataWake is not null && !WindowResting) Tick();
            })) Volatile.Write(ref dataWakeQueued, 0);
        }, null, Timeout.Infinite, false);
    }

    /// <summary>Detaches the event from the monitor before anything it uses is released.</summary>
    private void StopDataWake()
    {
        var wake = dataWake; dataWake = null;
        if (wake is null) return;
        dataWakeWait?.Unregister(null);
        model.SetWakeEvent(null);
        wake.Dispose();
    }
}
