namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private AutoResetEvent? dataWake;
    private RegisteredWaitHandle? dataWakeWait;
    private int dataWakeQueued;
    // True while the tick that runs is one the wake asked for: it is not a step of the timer, so the stages of the smoke run, which count timer ticks, skip it.
    private bool tickFromWake;
    private const uint WakeFromIntervalMs = 1000;

    /// <summary>
    /// Runs a refresh tick as soon as the collector publishes a sample, instead of at the next poll of the timer. The poll
    /// (at most 250 ms apart) still runs, so a library without the wake event, a minimized window and a paused monitor behave as before.
    /// At 250 ms the poll is already as fast as the data, and measured with the wake the processor time rose, so only intervals
    /// from one second up are woken.
    /// </summary>
    private void StartDataWake()
    {
        var wake = new AutoResetEvent(false);
        if (!model.SetWakeEvent(wake)) { wake.Dispose(); return; }
        dataWake = wake;
        dataWakeWait = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => {
            // A window at rest only ticks on the timer; IsIconic is safe off the UI thread.
            if (model.Interval < WakeFromIntervalMs || hiddenStart || IsIconic(windowHandle) || Interlocked.Exchange(ref dataWakeQueued, 1) == 1) return;
            if (!DispatcherQueue.TryEnqueue(() => {
                Volatile.Write(ref dataWakeQueued, 0);
                if (dataWake is null || WindowResting) return;
                tickFromWake = true;
                try { Tick(); } finally { tickFromWake = false; }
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
