using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

/// <summary>What a tick does about the memory of a window nobody looks at.</summary>
internal enum IdleAction { None, Release, Restore }

/// <summary>
/// Gives memory back while nobody looks at the window. After ten minutes hidden or minimized the caches that rebuild
/// themselves are dropped and the working set is trimmed, once; the next such stretch starts counting again.
/// </summary>
internal static partial class IdleMemory
{
    internal const long DelayMs = 10 * 60 * 1000;

    /// <summary>Since when the window rests, in milliseconds of a steady clock, and whether this stretch already released.</summary>
    internal readonly record struct State(long RestingSince, bool Released)
    {
        internal static State Visible => new(-1, false);
    }

    /// <summary>
    /// The timing decision, asked about once a second: the state to keep and what to do now. A visible window forgets the
    /// stretch, so nothing is ever released while it is on screen, and the first tick after a release that finds the
    /// window back brings the released things back.
    /// </summary>
    internal static (State Next, IdleAction Action) Step(State state, bool resting, long nowMs)
    {
        if (!resting) return (State.Visible, state.Released ? IdleAction.Restore : IdleAction.None);
        if (state.RestingSince < 0) return (new State(nowMs, false), IdleAction.None);
        if (state.Released || nowMs - state.RestingSince < DelayMs) return (state, IdleAction.None);
        return (state with { Released = true }, IdleAction.Release);
    }

    /// <summary>
    /// Collects what the dropped caches held and takes the pages the process does not touch out of its working set.
    /// It runs on a pool thread: pending finalizers release objects of the UI thread, which must stay free to answer.
    /// </summary>
    internal static void Collect() => ThreadPool.QueueUserWorkItem(_ => {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        Trim();
    });

    /// <summary>Removes as many pages as possible from the working set; they come back as they are used.</summary>
    internal static bool Trim() => SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long start = 5_000;
        var state = State.Visible;
        IdleAction action;
        (state, action) = Step(state, false, start);
        Require(state == State.Visible && action == IdleAction.None, "A visible window started the idle stretch.");
        for (long visible = 0; visible <= 3 * DelayMs; visible += DelayMs / 2) {
            (state, action) = Step(state, false, start + visible);
            Require(state == State.Visible && action == IdleAction.None, "Memory was released while the window was visible.");
        }
        (state, action) = Step(state, true, start);
        Require(state == new State(start, false) && action == IdleAction.None, "The idle stretch did not start when the window was hidden.");
        (state, action) = Step(state, true, start + DelayMs - 1);
        Require(state == new State(start, false) && action == IdleAction.None, "Memory was released before ten minutes passed.");
        (state, action) = Step(state, true, start + DelayMs);
        Require(state == new State(start, true) && action == IdleAction.Release && DelayMs == 600_000, "Memory was not released after ten minutes hidden.");
        for (long later = 1; later <= 3 * DelayMs; later += DelayMs / 4) {
            (state, action) = Step(state, true, start + DelayMs + later);
            Require(state == new State(start, true) && action == IdleAction.None, "One hidden stretch released memory twice.");
        }
        (state, action) = Step(state, false, start + 5 * DelayMs);
        Require(state == State.Visible && action == IdleAction.Restore, "Showing the window did not bring the released things back.");
        (state, action) = Step(state, false, start + 5 * DelayMs + 1);
        Require(state == State.Visible && action == IdleAction.None, "The released things were brought back twice.");
        (state, action) = Step(state, true, start + 5 * DelayMs + 1);
        (state, action) = Step(state, false, start + 5 * DelayMs + DelayMs / 2);
        Require(state == State.Visible && action == IdleAction.None, "A short hidden stretch that released nothing asked for a restore.");
        (state, action) = Step(state, true, start + 6 * DelayMs);
        Require(state == new State(start + 6 * DelayMs, false) && action == IdleAction.None, "A stretch interrupted by the window counted towards the next one.");
        (state, action) = Step(state, true, start + 7 * DelayMs);
        Require(state.Released && action == IdleAction.Release, "A second hidden stretch did not release memory again.");
        (state, action) = Step(new State(start, false), true, start - 1);
        Require(state == new State(start, false) && action == IdleAction.None, "A clock that stepped back released memory.");
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);
}

public sealed partial class MainWindow
{
    private IdleMemory.State idleMemory = IdleMemory.State.Visible;

    /// <summary>
    /// Called about once a second, and with the first tick of a window that is back. When the window has rested long
    /// enough it drops the icon caches and the drawn charts. The rows on screen keep their pictures, a row shown later
    /// loads its icon again, and the charts are drawn again as soon as the window is back.
    /// </summary>
    private void ReleaseIdleMemory(bool resting)
    {
        (idleMemory, var action) = IdleMemory.Step(idleMemory, resting, Environment.TickCount64);
        if (action == IdleAction.Restore) ChartView.RestoreGeometry();
        if (action != IdleAction.Release) return;
        ProcessIcons.ReleaseCache(); ProcessIconView.ReleaseCache(); ChartView.ReleaseGeometry();
        startupIcons.Clear(); startupImagePaths.Clear();
        IdleMemory.Collect();
    }
}
