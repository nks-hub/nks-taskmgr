using System.Globalization;

namespace NksTaskMgr.WinUI;

/// <summary>Maps between the pixels of a plot and wall-clock milliseconds since 1970.</summary>
internal static class HistoryAxis
{
    /// <summary>The moment under a pixel; a pixel outside the plot gives the nearest edge.</summary>
    internal static long TimeAt(double x, double width, long startMs, long endMs)
    {
        if (!(width > 0) || !double.IsFinite(width) || !double.IsFinite(x) || endMs <= startMs) return startMs;
        return startMs + (long)Math.Round(Math.Clamp(x / width, 0, 1) * (endMs - startMs));
    }

    /// <summary>The pixel of a moment, held to the plot.</summary>
    internal static double XAt(long timeMs, double width, long startMs, long endMs)
    {
        if (!(width > 0) || !double.IsFinite(width) || endMs <= startMs) return 0;
        return Math.Clamp((timeMs - startMs) / (double)(endMs - startMs), 0, 1) * width;
    }

    /// <summary>Left edge and width of the frame that stands for [startMs, endMs) in a strip that shows [periodStartMs, periodEndMs); never thinner than <paramref name="minimum"/>.</summary>
    internal static (double Left, double Width) Frame(long periodStartMs, long periodEndMs, long startMs, long endMs, double width, double minimum = 6)
    {
        if (!(width > 0) || !double.IsFinite(width)) return (0, 0);
        double left = XAt(startMs, width, periodStartMs, periodEndMs), right = XAt(endMs, width, periodStartMs, periodEndMs);
        double size = Math.Min(width, Math.Max(minimum, right - left));
        return (Math.Min(left, width - size), size);
    }
}

/// <summary>What the user has marked in the graph: a moment (anchor equals cursor) or a stretch from the anchor to the cursor.</summary>
internal readonly record struct HistoryPick(long AnchorMs, long CursorMs)
{
    internal long StartMs => Math.Min(AnchorMs, CursorMs);
    internal long EndMs => Math.Max(AnchorMs, CursorMs);
    internal bool Point => AnchorMs == CursorMs;
}

/// <summary>What the table under the graph lists: the processes of a moment, of a stretch, or the processes that started and ended in a stretch.</summary>
internal enum HistoryScopeMode { Moment, Stretch, Events }

/// <summary>What the table of processes shows: one moment, or the averages over a stretch.</summary>
internal readonly record struct HistoryScope(HistoryScopeMode Mode, long StartMs, long EndMs, bool Selected)
{
    internal bool Moment => Mode == HistoryScopeMode.Moment;

    /// <summary>
    /// A pinned moment is shown as a moment and a stretch as a stretch; the switch of the table can ask for the other. Without
    /// a selection the moment is the newest one of the visible window and the stretch is the whole window. A stretch asked
    /// for while only a moment is pinned is the visible window, and a moment asked for while a stretch is selected is its end. The
    /// starts and ends of processes are listed for the stretch, so they take the range a stretch takes.
    /// </summary>
    internal static HistoryScope Choose(HistoryPick? pick, long windowStartMs, long windowEndMs, HistoryScopeMode? wanted)
    {
        var mode = wanted ?? (pick is { Point: true } ? HistoryScopeMode.Moment : HistoryScopeMode.Stretch);
        if (mode == HistoryScopeMode.Moment) {
            long at = pick?.CursorMs ?? windowEndMs;
            return new(mode, at, at, pick is not null);
        }
        return pick is { Point: false } stretch ? new(mode, stretch.StartMs, stretch.EndMs, true) : new(mode, windowStartMs, windowEndMs, false);
    }
}

/// <summary>
/// The visible window of the Prostředky page within its period, the selection inside it and the zoom steps that led to it.
/// The period always ends now and is moved along with the clock. A window that ends now follows the clock; one the user moved
/// away keeps its place until the period starts to pass it. Times are milliseconds since 1970, and nothing here touches XAML.
/// </summary>
internal sealed class HistoryWindow
{
    internal static readonly int[] PeriodSeconds = [3600, 10_800, 86_400, 259_200, 604_800, 2_592_000];
    internal const int DefaultPeriodSeconds = 86_400;
    internal const long MinimumWindowMs = 30_000, MinimumStretchMs = 5_000;
    private const int MaximumZoomSteps = 16;
    private readonly List<(long Start, long End, bool Following)> zoomed = [];
    private bool lastWasWheel;

    internal HistoryWindow(long nowMs, long periodMs)
    {
        NowMs = nowMs; PeriodMs = Math.Max(MinimumWindowMs, periodMs);
        StartMs = nowMs - PeriodMs; EndMs = nowMs; Following = true;
    }

    internal long NowMs { get; private set; }
    internal long PeriodMs { get; private set; }
    internal long PeriodStartMs => NowMs - PeriodMs;
    internal long StartMs { get; private set; }
    internal long EndMs { get; private set; }
    internal long LengthMs => EndMs - StartMs;
    /// <summary>True while the window ends now and moves with the clock.</summary>
    internal bool Following { get; private set; }
    /// <summary>How close to now the end of a moved window counts as now; the view sets it to a few pixels of its strip.</summary>
    internal long SnapMs { get; set; }
    internal HistoryPick? Pick { get; private set; }
    internal HistoryScopeMode? ModeChoice { get; private set; }
    internal bool CanUnzoom => zoomed.Count > 0;
    internal HistoryScope Scope => HistoryScope.Choose(Pick, StartMs, EndMs, ModeChoice);
    private long MinimumMs => Math.Min(MinimumWindowMs, PeriodMs);

    /// <summary>The periods to offer: the usual ones up to the first that reaches the oldest recorded moment, and the shortest one when nothing is recorded.</summary>
    internal static int[] Periods(long firstMs, long nowMs)
    {
        long span = firstMs > 0 && nowMs > firstMs ? nowMs - firstMs : 0;
        var result = new List<int>(PeriodSeconds.Length);
        foreach (int seconds in PeriodSeconds) {
            result.Add(seconds);
            if (seconds * 1000L >= span) break;
        }
        return [.. result];
    }

    /// <summary>The longest offered period that does not exceed the wanted one, and the shortest when all of them do.</summary>
    internal static int Resolve(int wantedSeconds, ReadOnlySpan<int> available)
    {
        if (available.IsEmpty) return PeriodSeconds[0];
        int best = available[0];
        foreach (int seconds in available) if (seconds <= wantedSeconds) best = seconds;
        return best;
    }

    /// <summary>The period saved in the session; anything but a known period is the default.</summary>
    internal static int Parse(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && Array.IndexOf(PeriodSeconds, value) >= 0 ? value : DefaultPeriodSeconds;

    /// <summary>Takes in the clock. A following window moves with it; any other is held to the period, which has moved as well.</summary>
    internal void Tick(long nowMs)
    {
        long length = LengthMs;
        NowMs = nowMs;
        if (Following) { EndMs = nowMs; StartMs = nowMs - length; }
        Clamp();
    }

    /// <summary>Chooses a period: the window becomes the whole of it, follows the clock again, and the zoom steps are forgotten.</summary>
    internal void SetPeriod(long periodMs)
    {
        PeriodMs = Math.Max(MinimumWindowMs, periodMs);
        zoomed.Clear(); lastWasWheel = false;
        StartMs = NowMs - PeriodMs; EndMs = NowMs; Following = true;
    }

    /// <summary>Moves the window, keeping its length, and keeps it inside the period.</summary>
    internal void MoveBy(long deltaMs)
    {
        long length = LengthMs;
        StartMs += deltaMs; EndMs = StartMs + length;
        Settle();
    }

    /// <summary>Moves the window to end now; its length stays.</summary>
    internal void GoNow()
    {
        long length = LengthMs;
        EndMs = NowMs; StartMs = NowMs - length;
        Settle();
    }

    internal void SetStart(long ms)
    {
        StartMs = Math.Clamp(ms, PeriodStartMs, Math.Max(PeriodStartMs, EndMs - MinimumMs));
        Settle();
    }

    internal void SetEnd(long ms)
    {
        EndMs = Math.Clamp(ms, Math.Min(NowMs, StartMs + MinimumMs), NowMs);
        Settle();
    }

    /// <summary>Shows [a, b] in the window, widened to the shortest window when it is shorter, and remembers what was shown before.</summary>
    internal void ZoomTo(long a, long b)
    {
        long start = Math.Min(a, b), end = Math.Max(a, b);
        Push(false);
        if (end - start < MinimumMs) { start -= (MinimumMs - (end - start)) / 2; end = start + MinimumMs; }
        StartMs = start; EndMs = end;
        Settle();
    }

    /// <summary>Scales the window around a moment, which keeps its place on the screen; a factor below 1 zooms in. A run of wheel steps is one step to undo.</summary>
    internal void ZoomAround(long timeMs, double factor)
    {
        if (!(factor > 0) || !double.IsFinite(factor)) return;
        long length = LengthMs, next = (long)Math.Clamp(length * factor, MinimumMs, PeriodMs);
        if (next == length) return;
        double fraction = length > 0 ? Math.Clamp((timeMs - StartMs) / (double)length, 0, 1) : .5;
        Push(true);
        StartMs = timeMs - (long)Math.Round(fraction * next); EndMs = StartMs + next;
        Settle();
    }

    /// <summary>Goes back to the window before the last zoom; false when there is none.</summary>
    internal bool UndoZoom()
    {
        if (zoomed.Count == 0) return false;
        var (start, end, following) = zoomed[^1];
        zoomed.RemoveAt(zoomed.Count - 1);
        lastWasWheel = false;
        StartMs = start; EndMs = end;
        if (following) { EndMs = NowMs; StartMs = NowMs - (end - start); }
        Settle();
        return true;
    }

    /// <summary>The Escape key: clears the selection, and only when there is none, undoes the last zoom.</summary>
    internal bool Escape() => ClearPick() || UndoZoom();

    internal void Pin(long ms) { Pick = new(ms, ms); ModeChoice = null; }

    /// <summary>Marks the stretch between two moments; a stretch shorter than a frame is the moment where it ended.</summary>
    internal void Select(long a, long b)
    {
        if (Math.Abs(b - a) < MinimumStretchMs) { Pin(b); return; }
        Pick = new(a, b); ModeChoice = null;
    }

    /// <summary>Moves the free end of the selection, or starts a stretch from the moment that was pinned.</summary>
    internal void ExtendTo(long ms)
    {
        ms = Math.Clamp(ms, StartMs, EndMs);
        Pick = new(Pick?.AnchorMs ?? ms, ms); ModeChoice = null;
    }

    /// <summary>Moves the pinned moment, or the free end of a stretch collapsed to a moment, by the given time; without a selection it starts at the end of the window.</summary>
    internal void MoveMoment(long deltaMs) => Pin(Math.Clamp((Pick?.CursorMs ?? EndMs) + deltaMs, StartMs, EndMs));

    internal bool ClearPick()
    {
        if (Pick is null) return false;
        Pick = null; ModeChoice = null;
        return true;
    }

    internal void ChooseMode(HistoryScopeMode mode) => ModeChoice = mode;

    /// <summary>
    /// Shows what a command asked for: the period that reaches back to it, with the moment pinned or the stretch selected and,
    /// when a stretch fills little of the window, zoomed to with a margin on both sides.
    /// </summary>
    internal void Reveal(long startMs, long endMs, ReadOnlySpan<int> availableSeconds)
    {
        long first = Math.Min(startMs, endMs), last = Math.Max(startMs, endMs);
        long reach = NowMs - first;
        int period = availableSeconds.IsEmpty ? PeriodSeconds[0] : availableSeconds[^1];
        foreach (int seconds in availableSeconds) if (seconds * 1000L >= reach) { period = seconds; break; }
        if (period * 1000L != PeriodMs || !Following || zoomed.Count > 0) SetPeriod(period * 1000L);
        Select(first, last);
        if (Pick is { Point: false } stretch && stretch.EndMs - stretch.StartMs < LengthMs / 4) {
            long margin = (stretch.EndMs - stretch.StartMs) / 2;
            ZoomTo(stretch.StartMs - margin, stretch.EndMs + margin);
        }
    }

    private void Push(bool wheel)
    {
        if (!(wheel && lastWasWheel)) {
            zoomed.Add((StartMs, EndMs, Following));
            if (zoomed.Count > MaximumZoomSteps) zoomed.RemoveAt(0);
        }
        lastWasWheel = wheel;
    }

    private void Clamp()
    {
        long length = Math.Clamp(EndMs - StartMs, MinimumMs, PeriodMs);
        StartMs = Math.Clamp(StartMs, PeriodStartMs, NowMs - length); EndMs = StartMs + length;
    }

    /// <summary>Holds the window inside the period, and lets it follow the clock when it ends within the snap distance of now.</summary>
    private void Settle()
    {
        Clamp();
        Following = EndMs >= NowMs - SnapMs;
        if (!Following) return;
        long length = LengthMs;
        EndMs = NowMs; StartMs = NowMs - length;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long now = 1_900_000_000_000, hour = 3_600_000, minute = 60_000;

        Require(HistoryAxis.TimeAt(0, 800, 1000, 9000) == 1000 && HistoryAxis.TimeAt(800, 800, 1000, 9000) == 9000 && HistoryAxis.TimeAt(200, 800, 1000, 9000) == 3000
            && HistoryAxis.TimeAt(-50, 800, 1000, 9000) == 1000 && HistoryAxis.TimeAt(5000, 800, 1000, 9000) == 9000 && HistoryAxis.TimeAt(10, 0, 1000, 9000) == 1000
            && HistoryAxis.TimeAt(double.NaN, 800, 1000, 9000) == 1000 && HistoryAxis.TimeAt(10, 800, 9000, 1000) == 9000,
            "A pixel was not mapped to its moment, or one outside the plot was not held to its edge.");
        Require(HistoryAxis.XAt(3000, 800, 1000, 9000) == 200 && HistoryAxis.XAt(0, 800, 1000, 9000) == 0 && HistoryAxis.XAt(99_999, 800, 1000, 9000) == 800
            && HistoryAxis.XAt(3000, 800, 5, 5) == 0 && HistoryAxis.XAt(3000, -1, 1000, 9000) == 0, "A moment was not mapped to its pixel.");
        for (long time = 1000; time <= 9000; time += 250) Require(HistoryAxis.TimeAt(HistoryAxis.XAt(time, 1600, 1000, 9000), 1600, 1000, 9000) == time, "Pixels and moments do not map back and forth.");
        Require(HistoryAxis.Frame(0, 1000, 250, 500, 400) is { Left: 100, Width: 100 } && HistoryAxis.Frame(0, 1000, 999, 1000, 400) is { Left: 394, Width: 6 }
            && HistoryAxis.Frame(0, 1000, 0, 1000, 400) is { Left: 0, Width: 400 } && HistoryAxis.Frame(0, 1000, 300, 300, 400) is { Width: 6 } && HistoryAxis.Frame(0, 1000, 0, 5, 0) == (0, 0),
            "The frame of the window was not drawn within the strip.");

        var pick = new HistoryPick(500, 200);
        Require(pick.StartMs == 200 && pick.EndMs == 500 && !pick.Point && new HistoryPick(7, 7).Point, "The ends of a selection were not told apart.");
        Require(HistoryScope.Choose(null, 100, 900, null) == new HistoryScope(HistoryScopeMode.Stretch, 100, 900, false)
            && HistoryScope.Choose(null, 100, 900, HistoryScopeMode.Moment) == new HistoryScope(HistoryScopeMode.Moment, 900, 900, false)
            && HistoryScope.Choose(new HistoryPick(300, 300), 100, 900, null) == new HistoryScope(HistoryScopeMode.Moment, 300, 300, true)
            && HistoryScope.Choose(new HistoryPick(300, 300), 100, 900, HistoryScopeMode.Stretch) == new HistoryScope(HistoryScopeMode.Stretch, 100, 900, false)
            && HistoryScope.Choose(pick, 100, 900, null) == new HistoryScope(HistoryScopeMode.Stretch, 200, 500, true)
            && HistoryScope.Choose(pick, 100, 900, HistoryScopeMode.Moment) == new HistoryScope(HistoryScopeMode.Moment, 200, 200, true)
            && HistoryScope.Choose(pick, 100, 900, HistoryScopeMode.Events) == new HistoryScope(HistoryScopeMode.Events, 200, 500, true)
            && HistoryScope.Choose(null, 100, 900, HistoryScopeMode.Events) == new HistoryScope(HistoryScopeMode.Events, 100, 900, false)
            && HistoryScope.Choose(new HistoryPick(300, 300), 100, 900, HistoryScopeMode.Events) == new HistoryScope(HistoryScopeMode.Events, 100, 900, false)
            && !HistoryScope.Choose(null, 100, 900, HistoryScopeMode.Events).Moment,
            "The table of processes chose a moment or a stretch the selection does not give.");

        Require(Periods(0, now).SequenceEqual([3600]) && Periods(now - 5 * hour, now).SequenceEqual([3600, 10_800, 86_400]) && Periods(now - 3 * hour, now).SequenceEqual([3600, 10_800])
            && Periods(now - 40L * 86_400_000, now).SequenceEqual(PeriodSeconds) && Periods(now + hour, now).SequenceEqual([3600]) && Periods(now - 40_000, now).SequenceEqual([3600]),
            "The periods offered do not stop at the first one that reaches the oldest recorded moment.");
        Require(Resolve(604_800, [3600, 10_800, 86_400]) == 86_400 && Resolve(10_800, [3600, 10_800, 86_400]) == 10_800 && Resolve(100, [3600, 10_800]) == 3600
            && Resolve(86_400, []) == 3600 && Parse("259200") == 259_200 && Parse("2592000") == 2_592_000 && Parse("100") == DefaultPeriodSeconds && Parse(null) == DefaultPeriodSeconds
            && Parse("-3600") == DefaultPeriodSeconds && Parse("1h") == DefaultPeriodSeconds && Parse("99999999999999999999") == DefaultPeriodSeconds, "A saved period was not restored, or an unknown one was accepted.");
        Require(Array.TrueForAll(PeriodSeconds, seconds => Parse(seconds.ToString(CultureInfo.InvariantCulture)) == seconds) && DefaultPeriodSeconds == 86_400 && Array.IndexOf(PeriodSeconds, DefaultPeriodSeconds) >= 0,
            "The default period is not one of the periods.");

        // A period of one hour: the window is all of it and follows the clock.
        var window = new HistoryWindow(now, hour) { SnapMs = 1000 };
        Require(window.StartMs == now - hour && window.EndMs == now && window.Following && window.PeriodStartMs == now - hour && !window.CanUnzoom, "A new window is not the whole period ending now.");
        window.Tick(now + 5 * minute);
        Require(window.EndMs == now + 5 * minute && window.StartMs == now + 5 * minute - hour && window.Following && window.PeriodStartMs == window.StartMs, "A following window did not move with the clock.");

        // Moving: held to the period at both ends, and following again once it reaches now.
        window.ZoomTo(window.EndMs - 20 * minute, window.EndMs - 10 * minute);
        Require(window.LengthMs == 10 * minute && !window.Following && window.CanUnzoom, "A zoom to the middle of a window kept following the clock.");
        long length = window.LengthMs;
        window.MoveBy(-3 * hour);
        Require(window.StartMs == window.PeriodStartMs && window.LengthMs == length && !window.Following, "A window moved before the start of the period.");
        window.MoveBy(10 * hour);
        Require(window.EndMs == window.NowMs && window.Following && window.LengthMs == length, "A window moved past now did not stop there and follow the clock.");
        window.MoveBy(-2 * minute);
        Require(!window.Following && window.EndMs == window.NowMs - 2 * minute, "A window that left now still follows it.");
        window.Tick(window.NowMs + minute);
        Require(window.EndMs == window.NowMs - 3 * minute && !window.Following, "A window that was moved away from now moved with the clock.");
        window.MoveBy(3 * minute - 500);
        Require(window.Following && window.EndMs == window.NowMs, "A window moved to within the snap distance of now did not follow it.");
        window.GoNow();
        Require(window.Following && window.EndMs == window.NowMs && window.LengthMs == length, "The button of the current time did not bring the window back.");

        // Resizing at both edges and the shortest window.
        window.SetStart(window.EndMs - 5 * minute);
        Require(window.LengthMs == 5 * minute && window.Following, "The left edge did not move.");
        window.SetStart(window.EndMs + hour);
        Require(window.LengthMs == MinimumWindowMs, "The window became shorter than the shortest window.");
        window.SetStart(0);
        Require(window.StartMs == window.PeriodStartMs && window.LengthMs == hour, "The left edge went before the period.");
        window.SetEnd(window.NowMs - 20 * minute);
        Require(window.EndMs == window.NowMs - 20 * minute && !window.Following && window.StartMs == window.PeriodStartMs, "The right edge did not move.");
        window.SetEnd(window.StartMs - 5);
        Require(window.LengthMs == MinimumWindowMs, "The right edge made the window shorter than the shortest.");
        window.SetEnd(window.NowMs + hour);
        Require(window.Following && window.EndMs == window.NowMs, "The right edge went past now.");

        // Zoom and its undo, also through a clock that moved on.
        window.SetPeriod(hour);
        window.ZoomTo(now + 5 * minute - 40 * minute, now + 5 * minute - 30 * minute);
        window.ZoomTo(window.StartMs + 2 * minute, window.StartMs + 4 * minute);
        Require(window.LengthMs == 2 * minute && window.CanUnzoom, "A second zoom did not narrow the window.");
        Require(window.UndoZoom() && window.LengthMs == 10 * minute && window.UndoZoom() && window.LengthMs == hour && window.Following && window.EndMs == window.NowMs && !window.UndoZoom(),
            "Undoing the zooms did not return the window step by step, or followed a clock that stood still.");
        window.ZoomTo(window.NowMs - 10 * minute, window.NowMs);
        Require(window.Following && window.EndMs == window.NowMs && window.LengthMs == 10 * minute, "A zoom that ends now stopped following the clock.");
        window.Tick(window.NowMs + 4 * minute);
        Require(window.UndoZoom() && window.Following && window.LengthMs == hour && window.EndMs == window.NowMs, "An undo after the clock moved on did not end now.");
        window.ZoomTo(window.NowMs - 30 * minute, window.NowMs - 29 * minute);
        window.ZoomTo(window.NowMs - 29 * minute, window.NowMs - 29 * minute + 10);
        Require(window.LengthMs == MinimumWindowMs && window.CanUnzoom, "A zoom to a moment did not give the shortest window.");

        // The wheel: the moment under the pointer keeps its place, one gesture is one step to undo, and the limits hold.
        window.SetPeriod(hour);
        long under = window.StartMs + 15 * minute;
        double before = (under - window.StartMs) / (double)window.LengthMs;
        window.ZoomAround(under, .5);
        Require(window.LengthMs == 30 * minute && Math.Abs((under - window.StartMs) / (double)window.LengthMs - before) < 1e-6, "The wheel did not zoom around the pointer.");
        window.ZoomAround(under, .5); window.ZoomAround(under, .5);
        Require(window.LengthMs == 7 * minute + 30_000 && window.UndoZoom() && window.LengthMs == hour && window.Following && !window.CanUnzoom, "A turn of the wheel was more than one step to undo.");
        window.ZoomAround(under, .001);
        Require(window.LengthMs == MinimumWindowMs && window.StartMs >= window.PeriodStartMs && window.EndMs <= window.NowMs, "The wheel zoomed beyond the shortest window.");
        window.ZoomAround(window.StartMs, 1e9);
        Require(window.LengthMs == window.PeriodMs && window.StartMs == window.PeriodStartMs && window.Following, "The wheel zoomed out beyond the period.");
        long lengthBefore = window.LengthMs; window.ZoomAround(under, double.NaN); window.ZoomAround(under, 0); window.ZoomAround(under, -2);
        Require(window.LengthMs == lengthBefore, "A factor that is not a number changed the window.");
        for (int i = 0; i < 40; ++i) { window.ZoomTo(window.StartMs + 1000, window.EndMs - 1000); window.UndoZoom(); window.ZoomTo(window.StartMs + 1000, window.EndMs); }
        int steps = 0; while (window.UndoZoom()) ++steps;
        Require(steps <= MaximumZoomSteps, "The zoom steps to undo are not bounded.");

        // A window that the period has begun to pass is held to the period.
        window.SetPeriod(hour);
        window.ZoomTo(window.StartMs + 5 * minute, window.StartMs + 15 * minute);
        long first = window.StartMs;
        window.Tick(window.NowMs + 20 * minute);
        Require(window.StartMs == window.PeriodStartMs && window.StartMs > first && window.LengthMs == 10 * minute && !window.Following, "A window the period passed was not held to its start.");
        window.Tick(window.NowMs - 10 * hour);
        Require(window.EndMs <= window.NowMs && window.StartMs >= window.PeriodStartMs, "A clock set back left the window in the future.");

        // The selection.
        var selecting = new HistoryWindow(now, hour);
        Require(selecting.Pick is null && !selecting.ClearPick() && !selecting.Escape() && selecting.Scope == new HistoryScope(HistoryScopeMode.Stretch, now - hour, now, false),
            "A window without a selection did not show itself as a stretch.");
        selecting.Pin(now - 10 * minute);
        Require(selecting.Pick == new HistoryPick(now - 10 * minute, now - 10 * minute) && selecting.Scope.Moment && selecting.Scope.StartMs == now - 10 * minute, "A click did not pin a moment.");
        selecting.ChooseMode(HistoryScopeMode.Stretch);
        Require(!selecting.Scope.Moment && selecting.Scope.StartMs == now - hour && !selecting.Scope.Selected, "A stretch asked for while a moment is pinned is not the window.");
        selecting.Select(now - 30 * minute, now - 20 * minute);
        Require(selecting.Pick == new HistoryPick(now - 30 * minute, now - 20 * minute) && selecting.ModeChoice is null && selecting.Scope == new HistoryScope(HistoryScopeMode.Stretch, now - 30 * minute, now - 20 * minute, true),
            "A drag did not select a stretch, or kept the choice made for the selection before.");
        selecting.Select(now - 30 * minute + 4000, now - 30 * minute);
        Require(selecting.Pick == new HistoryPick(now - 30 * minute, now - 30 * minute), "A drag of less than a frame did not pin the moment where it ended.");
        selecting.Pin(now - 30 * minute); selecting.ExtendTo(now - 30 * minute + 15 * minute);
        Require(selecting.Pick == new HistoryPick(now - 30 * minute, now - 15 * minute), "Shift and an arrow did not extend the stretch from the pinned moment.");
        selecting.ExtendTo(now - 40 * minute);
        Require(selecting.Pick == new HistoryPick(now - 30 * minute, now - 40 * minute) && selecting.Pick!.Value.StartMs == now - 40 * minute, "A stretch did not extend past its anchor.");
        selecting.ExtendTo(now + 5 * hour);
        Require(selecting.Pick!.Value.CursorMs == now, "A stretch was extended past the window.");
        selecting.MoveMoment(-minute);
        Require(selecting.Pick == new HistoryPick(now - minute, now - minute), "An arrow did not collapse the stretch to a moment.");
        selecting.MoveMoment(-10 * hour);
        Require(selecting.Pick!.Value.CursorMs == selecting.StartMs, "A moment was moved out of the window.");
        selecting.ClearPick(); selecting.MoveMoment(-5 * minute);
        Require(selecting.Pick == new HistoryPick(now - 5 * minute, now - 5 * minute), "Without a selection the arrow did not start at the end of the window.");

        // Escape clears the selection first and the zoom after it.
        selecting.ZoomTo(now - 20 * minute, now - 10 * minute);
        Require(selecting.Pick is not null && selecting.Escape() && selecting.Pick is null && selecting.CanUnzoom && selecting.Escape() && !selecting.CanUnzoom && selecting.LengthMs == hour && !selecting.Escape(),
            "Escape did not clear the selection before the zoom.");

        // A command that opens the page at a moment or a stretch.
        int[] offered = [3600, 10_800, 86_400];
        var reveal = new HistoryWindow(now, hour);
        reveal.Reveal(now - 2 * hour, now - 2 * hour, offered);
        Require(reveal.PeriodMs == 3 * hour && reveal.Pick == new HistoryPick(now - 2 * hour, now - 2 * hour) && reveal.Following, "A moment from two hours ago was not revealed in the period that holds it.");
        reveal.Reveal(now - 10 * hour, now - 10 * hour + 20 * minute, offered);
        Require(reveal.PeriodMs == 24 * hour && reveal.LengthMs == 40 * minute && reveal.StartMs == now - 10 * hour - 10 * minute && reveal.Pick == new HistoryPick(now - 10 * hour, now - 10 * hour + 20 * minute),
            "A short stretch was not zoomed to with a margin.");
        Require(reveal.Escape() && reveal.Escape() && reveal.LengthMs == 24 * hour, "A revealed stretch could not be taken back to the period.");
        reveal.Reveal(now - 100 * hour, now - 100 * hour, offered);
        Require(reveal.PeriodMs == 24 * hour && reveal.Pick!.Value.CursorMs == now - 100 * hour, "A moment older than every period was not shown in the longest one.");
        reveal.Reveal(now - 3 * hour, now - hour, [3600]);
        Require(reveal.PeriodMs == hour, "A command asked for a period that is not offered.");

        // Marks on the time axis.
        var ticks = new List<long>();
        long Zone(long utc) => 2 * hour;
        HistoryTicks.Build(now - 2 * hour, now, 8, Zone, ticks);
        Require(ticks.Count is >= 2 and <= 9 && ticks.All(tick => tick >= now - 2 * hour && tick <= now && (tick + 2 * hour) % (HistoryTicks.StepFor(2 * hour, 8)) == 0)
            && ticks.Zip(ticks.Skip(1), (a, b) => b - a).All(gap => gap == HistoryTicks.StepFor(2 * hour, 8)), "The marks on the time axis are not on round times of the local clock.");
        HistoryTicks.Build(now - 30_000, now, 3, Zone, ticks);
        Require(ticks.Count is >= 1 and <= 4 && HistoryTicks.StepFor(30_000, 3) == 10_000 && HistoryTicks.StepFor(40L * 86_400_000, 8) == 7 * 86_400_000L && HistoryTicks.StepFor(hour, 1) == hour,
            "The shortest window got marks that are not seconds apart.");
        HistoryTicks.Build(now, now, 8, Zone, ticks); Require(ticks.Count == 0, "An empty window got marks.");
        HistoryTicks.Build(now - hour, now, 0, Zone, ticks); Require(ticks.Count == 0, "A plot with no room for a mark got one.");
    }
}

/// <summary>Round moments for the labels of a time axis, on the clock the user reads.</summary>
internal static class HistoryTicks
{
    private static readonly long[] Steps = [10_000, 30_000, 60_000, 300_000, 600_000, 900_000, 1_800_000, 3_600_000, 10_800_000, 21_600_000, 43_200_000, 86_400_000, 172_800_000, 604_800_000];

    /// <summary>The shortest round step that gives a span no more than <paramref name="maxCount"/> marks.</summary>
    internal static long StepFor(long spanMs, int maxCount)
    {
        foreach (long step in Steps) if (spanMs / (double)step <= Math.Max(1, maxCount)) return step;
        return Steps[^1];
    }

    /// <summary>The multiples of a round step inside [startMs, endMs] on the local clock; <paramref name="utcOffsetMs"/> gives the offset of that clock at a moment.</summary>
    internal static void Build(long startMs, long endMs, int maxCount, Func<long, long> utcOffsetMs, List<long> result)
    {
        result.Clear();
        if (endMs <= startMs || maxCount < 1) return;
        long step = StepFor(endMs - startMs, maxCount), offset = utcOffsetMs(startMs);
        long local = (long)Math.Ceiling((startMs + offset) / (double)step) * step;
        for (int i = 0; i < 128; ++i, local += step) {
            long time = local - utcOffsetMs(local - offset);
            if (time > endMs) break;
            if (time >= startMs) result.Add(time);
        }
    }
}
