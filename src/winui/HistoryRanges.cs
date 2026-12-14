using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Gives the charts of one page their lines for a window longer than memory holds. A chart hands in the series it draws
/// from memory and gets one joined with the buckets read from disk. The reading runs on the history worker; until it is
/// in, a chart is told to keep the picture it has. Everything here belongs to the UI thread.
/// </summary>
internal sealed class HistoryRanges
{
    private sealed class Line(HistorySeries live, HistorySeriesKey? key)
    {
        internal readonly HistorySeries Live = live, Joined = new();
        internal readonly HistorySeriesKey? Key = key;
        internal readonly List<HistoryGapSegment> Gaps = [];
        internal HistoryStored? Stored;
        internal (long Live, HistoryStored? Stored, HistoryGrid Grid, long Offset, int Gaps) Drawn = (-1, null, default, 0, -1);
        internal int Pass;
    }

    private sealed record Loaded(long StepMs, long From, int Count, HistorySeriesKey[] Keys, HistoryBucket[] Buckets, HistoryGap[] Gaps);

    private const int ForgetAfterPasses = 120;
    private const long RetryMs = 30_000;
    private readonly Dictionary<HistorySeries, Line> lines = new(ReferenceEqualityComparer.Instance), joined = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<HistorySeriesKey> wanted = [];
    private readonly HistoryJoin join = new();
    private readonly HistoryClock clock = new();
    private readonly long[] liveTimes = new long[HistorySeries.MaximumPoints];
    private readonly Metric[] liveValues = new Metric[HistorySeries.MaximumPoints];
    private readonly bool[] liveBreaks = new bool[HistorySeries.MaximumPoints];
    private HistoryGrid grid = HistoryGrid.For(HistoryRange.Seconds[^1], 0, 0);
    private HistoryGap[] gaps = [];
    private Task<Loaded>? pending;
    private object? noticeOwner;
    private long offsetNs, nowMs, loadedTo, loadedAtMs, failedAtMs;
    private int pass, gapsStamp, resets, pendingResets;
    private bool offsetKnown, failed;

    /// <summary>The store to read from; null in a launch that never opens it.</summary>
    internal HistoryDisk? Disk { get; set; }

    /// <summary>Tells under which identity the store keeps a series from memory; null for a series it does not record.</summary>
    internal Func<HistorySeries, HistorySeriesKey?> KeyOf { get; set; } = _ => null;

    /// <summary>One reading of the monotonic clock of the graphs and of the wall clock in milliseconds since 1970; only a check replaces it.</summary>
    internal Func<(long MonotonicNs, long WallMs)> Clocks { get; set; } = () => (NativeMonitor.MonotonicNowNs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    internal long StepNs => grid.StepMs * 1_000_000;

    /// <summary>How often the stored part of a window is read again: once per bucket, between one and five minutes.</summary>
    internal static long RefreshMs(long stepMs) => Math.Clamp(stepMs, 60_000, 300_000);

    /// <summary>Starts a pass over the charts of the page: fixes the buckets of the window that ends at <paramref name="nowNs"/>.</summary>
    internal void Begin(int seconds, double width, long nowNs)
    {
        ++pass; noticeOwner = null;
        ReadOffset();
        nowMs = WallMs(nowNs);
        grid = HistoryGrid.For(seconds, width, nowMs);
    }

    /// <summary>
    /// Replaces a series from memory by the one joined for the window of this pass. False means the stored part is still
    /// being read: the series is left alone and the chart keeps its picture.
    /// </summary>
    internal bool Resolve(ref HistorySeries? series)
    {
        if (series is null) return true;
        if (!lines.TryGetValue(series, out var line)) {
            lines.Add(series, line = new(series, KeyOf(series)));
            joined.Add(line.Joined, line);
        }
        line.Pass = pass;
        // Without a store, or after a read that failed, the window shows what memory holds and the legend says why.
        if (Readable && line.Key is not null && !failed && line.Stored?.StepMs != grid.StepMs) return false;
        int count = line.Live.CopyTo(liveTimes, liveValues, liveBreaks);
        var state = (line.Live.Revision, line.Stored, grid, offsetNs, gapsStamp);
        if (line.Drawn != state) {
            join.Run(grid, line.Stored, liveTimes.AsSpan(0, count), liveValues.AsSpan(0, count), liveBreaks.AsSpan(0, count), offsetNs);
            line.Joined.Load(join.Times.AsSpan(0, join.Count), join.Values.AsSpan(0, join.Count), join.Peaks.AsSpan(0, join.Count), join.Breaks.AsSpan(0, join.Count), StepNs);
            HistoryGaps.Segments(gaps, grid, join.Filled.AsSpan(0, grid.Count), nowMs, line.Gaps);
            line.Drawn = state;
        }
        series = line.Joined;
        return true;
    }

    /// <summary>Ends the pass: asks the worker for what the charts of the pass lack and forgets series no chart has asked for in a while.</summary>
    internal void End()
    {
        if (lines.Count > 0 && pass % ForgetAfterPasses == 0)
            foreach (var old in lines.Values.Where(line => pass - line.Pass >= ForgetAfterPasses).ToArray()) { lines.Remove(old.Live); joined.Remove(old.Joined); }
        // The times are compared both ways round, so that a clock set back does not hold the next read off.
        if (Disk is not { } disk || !Readable || pending is not null || failed && Math.Abs(nowMs - failedAtMs) < RetryMs) return;
        long from = long.MaxValue, liveFirst = long.MaxValue, storedTo = long.MaxValue;
        wanted.Clear();
        foreach (var line in lines.Values) {
            if (line.Pass != pass || line.Key is not { } key) continue;
            wanted.Add(key);
            // What does not reach back to the start of the window is read from there again, without waiting for the interval.
            if (line.Stored is { } stored && stored.Covers(grid)) storedTo = Math.Min(storedTo, stored.End); else from = grid.First;
            if (line.Live.Count > 0) liveFirst = Math.Min(liveFirst, line.Live.FirstTime);
        }
        if (wanted.Count == 0) return;
        if (from == long.MaxValue) {
            // Once per refresh interval, and at once for a series that fell behind while another device was shown.
            if (Math.Abs(nowMs - loadedAtMs) < RefreshMs(grid.StepMs) && storedTo >= loadedTo) return;
            // Everything memory covers is read again, so that the store also fills what memory missed.
            long covered = liveFirst == long.MaxValue ? long.MaxValue : HistoryRange.FloorDivide(liveFirst + offsetNs, StepNs) - 1;
            from = Math.Max(grid.First, Math.Min(storedTo - 2, covered));
        }
        long step = grid.StepMs, windowFrom = grid.FromMs, windowTo = grid.ToMs;
        int count = (int)(grid.First + grid.Count - from);
        if (count <= 0) return;
        var keys = wanted.ToArray();
        pendingResets = resets;
        pending = disk.Run(store => {
            var buckets = new HistoryBucket[keys.Length * count];
            // One pass over the files reads every series of the page; only a page with hundreds of them needs more.
            int perCall = Math.Max(1, Math.Min(NativeHistoryStore.MaximumSetSeries, NativeHistoryStore.MaximumSetBuckets / count));
            for (int start = 0; start < keys.Length; start += perCall) {
                int length = Math.Min(perCall, keys.Length - start);
                store.ReadSeriesSet(keys.AsSpan(start, length), from * step, (from + count) * step, buckets.AsSpan(start * count, length * count));
            }
            return new Loaded(step, from, count, keys, buckets, store.ReadGaps(windowFrom, windowTo, step, NativeHistoryStore.MaximumGaps, out _));
        });
    }

    /// <summary>Takes in what the worker has read. True when the charts have something new to draw.</summary>
    internal bool Poll()
    {
        if (pending is not { IsCompleted: true } task) return false;
        pending = null;
        if (task.IsCanceled) return false;
        if (task.IsFaulted) {
            // Observed here, so that the failure of a read never surfaces as an unobserved task exception.
            _ = task.Exception;
            failed = true; failedAtMs = nowMs;
            return true;
        }
        var loaded = task.Result;
        failed = false;
        // A read for buckets of another step (another window or width was chosen meanwhile) is of no use any more, and
        // one asked for before the history was deleted would bring the deleted values back.
        if (loaded.StepMs != grid.StepMs || pendingResets != resets) return true;
        loadedTo = loaded.From + loaded.Count; loadedAtMs = nowMs;
        gaps = loaded.Gaps; ++gapsStamp;
        foreach (var line in lines.Values) {
            int row = line.Key is { } key ? Array.IndexOf(loaded.Keys, key) : -1;
            if (row >= 0) line.Stored = HistoryStored.Splice(line.Stored, loaded.StepMs, grid.First, grid.Count, loaded.From, loaded.Buckets.AsSpan(row * loaded.Count, loaded.Count));
        }
        return true;
    }

    /// <summary>Forgets what was read, after the stored history was deleted.</summary>
    internal void Reset()
    {
        foreach (var line in lines.Values) line.Stored = null;
        gaps = []; ++gapsStamp; ++resets; loadedAtMs = 0; failed = false;
    }

    /// <summary>The highest value of a series over the window as the chart draws it, for the scale of an axis.</summary>
    internal double Maximum(HistorySeries live, long startNs, double minimum) =>
        lines.TryGetValue(live, out var line) && line.Drawn.Live >= 0 ? line.Joined.Maximum(startNs, minimum) : live.Maximum(startNs, minimum);

    /// <summary>The marked gaps of a joined series; empty for any other series.</summary>
    internal IReadOnlyList<HistoryGapSegment> Gaps(HistorySeries? series) => series is not null && joined.TryGetValue(series, out var line) ? line.Gaps : [];

    /// <summary>The marked gap of a joined series at a moment of the monotonic clock, within <paramref name="reachNs"/> of it.</summary>
    internal HistoryGapSegment? GapAt(HistorySeries? series, long timeNs, long reachNs) =>
        series is not null && joined.TryGetValue(series, out var line) ? HistoryGaps.At(line.Gaps, WallMs(timeNs), reachNs / 1_000_000) : null;

    /// <summary>
    /// The wall clock, in milliseconds since 1970, at a moment of a long window: by the offset of the last pass, the one
    /// the picture on screen was drawn with, so that a moment read off the picture is the moment the picture shows.
    /// </summary>
    internal long WallMs(long monotonicNs)
    {
        if (!offsetKnown) ReadOffset();
        return HistoryRange.FloorDivide(monotonicNs + offsetNs, 1_000_000);
    }

    /// <summary>
    /// Reads both clocks once. Called on every tick of the window, so that a wall clock that was set is noticed when it
    /// happens and not at the next long window; the offset of the pass is left alone.
    /// </summary>
    internal void FollowClock()
    {
        var (monotonicNs, wallMs) = Clocks();
        clock.Observe(monotonicNs, wallMs);
    }

    /// <summary>
    /// The wall clock as it stood at a moment that a window drawn from memory shows, for a lookup in the history on disk:
    /// the store stamped what it recorded then with that clock. The clocks are read anew for every lookup.
    /// </summary>
    internal long StampMs(long monotonicNs)
    {
        FollowClock();
        return clock.WallMsAt(monotonicNs);
    }

    private void ReadOffset()
    {
        // The offset stays until it has really moved, so samples keep their buckets from one pass to the next.
        FollowClock();
        offsetNs = clock.OffsetNs; offsetKnown = true;
    }

    /// <summary>A moment of the monotonic clock as the axis and the readout name it; with seconds while a bucket is shorter than a minute.</summary>
    internal string Moment(long monotonicNs, bool? seconds = null) =>
        HistoryRange.Moment(WallMs(monotonicNs), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), seconds ?? grid.StepMs < 60_000);

    /// <summary>
    /// Why the window shows less than it should, for the place of the legend. Only the first chart of a pass that asks
    /// gets the text, so a page of charts says it once.
    /// </summary>
    internal string? Notice(object owner)
    {
        string? text = Disk is null || Disk.State is { Stage: not HistoryDiskStage.Opening, Readable: false } ? Loc.T("Historie z disku není dostupná")
            : failed ? Loc.T("Historii z disku se nepodařilo načíst") : null;
        if (text is null || noticeOwner is not null && !ReferenceEquals(noticeOwner, owner)) return null;
        noticeOwner = owner;
        return text;
    }

    /// <summary>True while a long window shows less than it should, whichever chart says so.</summary>
    internal bool HasNotice => Disk is null || failed || Disk.State is { Stage: not HistoryDiskStage.Opening, Readable: false };

    private bool Readable => Disk?.State.Readable == true;

    /// <summary>Draws long windows from memory alone, from a store of its own in a temporary folder, and after a read that fails.</summary>
    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static Metric Sample(double value) => new() { Value = value, State = SampleState.Valid };
        static HistoryBucket Bucket(double average, double maximum) => new() { State = HistoryBucketState.Valid, Average = average, Minimum = average, Maximum = maximum, CoveragePermille = 1000 };

        // The points of a long window in a series: a point stands for its bucket, a gap is neither a zero nor crossed by a line.
        const long step = 15_000, stepNs = step * 1_000_000;
        var grid = new HistoryGrid(step, 1000, 12);
        var buckets = new HistoryBucket[12];
        for (int i = 0; i < buckets.Length; ++i) buckets[i] = i is 4 or 5 or 6 ? HistoryStored.Empty : Bucket(40 + i, 90);
        var join = new HistoryJoin();
        join.Run(grid, new HistoryStored(step, 1000, buckets), [], [], [], 0);
        var points = new HistorySeries();
        points.Load(join.Times.AsSpan(0, join.Count), join.Values.AsSpan(0, join.Count), join.Peaks.AsSpan(0, join.Count), join.Breaks.AsSpan(0, join.Count), stepNs);
        long origin = grid.First * stepNs, end = origin + 12 * stepNs;
        var shape = points.BuildShape(1200, 100, end, 180, 100);
        Require(points.Count == 9 && shape.Figures.Count == 2 && shape.Figures[0].Points.Length == 3 && shape.Figures[1].Points.Length == 4
            && shape.Figures.All(figure => figure.Start.Y < 100 && figure.Points.All(point => point.Y < 100)) && shape.Figures[0].Points[^1].X < 400 && shape.Figures[1].Start.X > 650,
            "A stretch without data was drawn as a zero or crossed by a line.");
        Require(points.At(origin + 1)?.Value.Value == 40 && points.At(origin + stepNs - 1)?.Value.Value == 40 && points.At(origin + stepNs)?.Value.Value == 41
            && points.At(origin + 4 * stepNs - 1)?.Value.Value == 43 && points.At(origin + 4 * stepNs + 1) is null && points.At(origin + 6 * stepNs) is null
            && points.At(origin + 7 * stepNs + 1)?.Value.Value == 47 && points.At(end - 1)?.Value.Value == 51 && points.At(end + stepNs) is null && points.At(origin - stepNs) is null,
            "The cursor does not read the point of the bucket it is in, or reads one inside a gap.");
        Require(points.Peak(points.At(origin + 1)!.Value.Time) == 90 && points.Peak(origin + 1) is null && new HistorySeries().Peak(0) is null, "A point lost the highest sample of its bucket.");
        long loaded = points.Revision;
        var copy = (Times: new long[HistorySeries.MaximumPoints], Values: new Metric[HistorySeries.MaximumPoints], Breaks: new bool[HistorySeries.MaximumPoints]);
        Require(points.CopyTo(copy.Times, copy.Values, copy.Breaks) == 9 && copy.Times[0] == origin + stepNs / 2 && copy.Values[8].Value == 51 && copy.Breaks[4] && !copy.Breaks[3] && !copy.Breaks[5],
            "The points of a series were not copied out in order.");
        points.Load([-5 * stepNs, -4 * stepNs], [Sample(1), Sample(2)], [3, 4], [false, false], stepNs);
        Require(points.Count == 2 && points.Revision == loaded + 1 && points.FirstTime == -5 * stepNs && points.At(-5 * stepNs - 10)?.Value.Value == 1 && points.Peak(-4 * stepNs) == 4,
            "A window that reaches before the start of the monotonic clock lost its points.");

        // Without a store the window shows what memory holds, and one chart of the page says why.
        var ranges = new HistoryRanges();
        long now = NativeMonitor.MonotonicNowNs;
        var live = new HistorySeries();
        for (int i = 60; i >= 1; --i) live.Append(now - i * 1_000_000_000L, Sample(10 + i % 3));
        ranges.Begin(10_800, 900, now);
        HistorySeries? shown = live, none = null;
        object first = new(), second = new();
        Require(ranges.Resolve(ref shown) && ranges.Resolve(ref none) && none is null && !ReferenceEquals(shown, live) && shown!.Count is >= 4 and <= 5 && ranges.StepNs == stepNs
            && shown.LastValue is { State: SampleState.Valid, Value: >= 10 and <= 12 } && shown.Peak(shown.LastTime) is >= 10 and <= 12 && shown.LastTime <= now && now - shown.FirstTime < 90_000_000_000,
            "A long window without a store does not show the samples memory holds.");
        Require(ranges.Notice(first) == Loc.T("Historie z disku není dostupná") && ranges.Notice(second) is null && ranges.Notice(first) is not null && ranges.Gaps(shown).Count == 0
            && ranges.Gaps(live).Count == 0 && ranges.GapAt(shown, now - 3_600_000_000_000, 0) is null && ranges.Maximum(live, now - 10_800_000_000_000, 1) is > 10 and < 14,
            "A missing store is not named once per page, or memory alone reports gaps.");
        long drawn = shown!.Revision;
        ranges.Begin(10_800, 900, now);
        HistorySeries? again = live;
        Require(ranges.Resolve(ref again) && ReferenceEquals(again, shown) && shown.Revision == drawn && ranges.Notice(second) is not null && ranges.Notice(first) is null,
            "An unchanged window was joined again, or the notice stayed with the chart of the pass before.");
        ranges.End();
        Require(!ranges.Poll(), "A window without a store asked for a read.");

        // The wall clock is set ahead an hour while a window from memory is on screen. A lookup on disk names a moment by
        // the clock that stood then; the long window keeps the offset of its picture until its next pass.
        const long secondNs = 1_000_000_000, hourMs = 3_600_000;
        long monotonic = 7_000 * secondNs, wall = 1_900_000_000_000;
        var stepped = new HistoryRanges { Clocks = () => (monotonic, wall) };
        stepped.Begin(10_800, 900, monotonic);
        Require(stepped.WallMs(monotonic) == wall && stepped.StampMs(monotonic) == wall && stepped.StampMs(monotonic - 300 * secondNs) == wall - 300_000,
            "A moment was not named by the clocks that were read.");
        monotonic += 600 * secondNs; wall += 600_000 + hourMs;
        stepped.FollowClock();
        monotonic += 300 * secondNs; wall += 300_000;
        Require(stepped.StampMs(monotonic) == wall && stepped.StampMs(monotonic - 120 * secondNs) == wall - 120_000, "A lookup after the wall clock was set used the offset from before.");
        Require(stepped.StampMs(monotonic - 360 * secondNs) == wall - 360_000 - hourMs && stepped.StampMs(monotonic - 900 * secondNs) == wall - 900_000 - hourMs,
            "A moment before the wall clock was set was not looked up by the clock of that moment.");
        Require(stepped.WallMs(monotonic) == wall - hourMs, "The offset of a long window moved under its picture.");
        stepped.Begin(10_800, 900, monotonic);
        Require(stepped.WallMs(monotonic) == wall && stepped.WallMs(monotonic - 900 * secondNs) == wall - 900_000, "A pass over a long window did not take up the clock that was set.");

        string root = Path.Combine(Path.GetTempPath(), "nks-history-ranges-" + Environment.ProcessId + "-" + Environment.TickCount64);
        HistoryDisk? disk = null;
        try {
            disk = new HistoryDisk(Path.Combine(root, "history"), HistorySettings.Default);
            SpinWait.SpinUntil(() => disk.State.Stage != HistoryDiskStage.Opening, 10_000);
            HistorySeriesKey key = new(HistoryChannel.Primary, 0, 0, "check-range", "");
            var written = disk.Run(store => { store.SubmitSeries([new(key, "", Sample(77))]); return store.Flush(10_000); });
            Require(disk.State.Readable && written.Wait(10_000) && written.Result, "The store of the check did not record.");
            var stored = new HistoryRanges { Disk = disk, KeyOf = _ => key };
            var memory = new HistorySeries();
            bool Read(out HistorySeries? line)
            {
                stored.Begin(10_800, 900, now = NativeMonitor.MonotonicNowNs);
                line = memory;
                bool ready = stored.Resolve(ref line);
                stored.End();
                return ready;
            }
            Require(!Read(out var pending) && ReferenceEquals(pending, memory) && stored.Notice(first) is null, "A window was drawn before its stored part was read.");
            Require(SpinWait.SpinUntil(stored.Poll, 10_000), "The stored part of a window was not read.");
            bool drew = Read(out var read);
            Require(drew && !ReferenceEquals(read, memory) && read!.Count == 1 && read.LastValue.Value == 77
                && read.Peak(read.LastTime) == 77 && stored.GapAt(read, now - 3_600_000_000_000, 0)?.Reason == HistoryGapReason.NoHistory && stored.Gaps(read).Count >= 1
                && stored.Maximum(memory, now - 10_800_000_000_000, 1) is > 77 and < 90 && stored.Notice(first) is null, "The stored part of a window was not drawn, or the time before it is not a gap.");
            memory.Append(NativeMonitor.MonotonicNowNs, Sample(11));
            Require(Read(out var both) && ReferenceEquals(both, read) && both!.Count is 1 or 2 && both.LastValue.Value is 11 or 77 && !stored.Poll(), "Memory and disk were not joined into one line.");
            // A longer window with buckets of the same step: what was read for the shorter one starts later than this
            // window, as it does after the clock was set back. The older part is asked for at once, not left blank.
            var longer = new HistoryRanges { Disk = disk, KeyOf = _ => key };
            bool Window(int seconds, double width, out HistorySeries? line)
            {
                longer.Begin(seconds, width, now = NativeMonitor.MonotonicNowNs);
                line = memory;
                bool ready = longer.Resolve(ref line);
                longer.End();
                return ready;
            }
            Require(!Window(10_800, 240, out _) && SpinWait.SpinUntil(longer.Poll, 10_000) && Window(10_800, 240, out var narrow) && longer.StepNs == 60_000_000_000
                && longer.GapAt(narrow, now - 3_600_000_000_000, 0)?.Reason == HistoryGapReason.NoHistory && !longer.Poll(), "A window of three hours in minutes was not read once.");
            Require(Window(86_400, 1500, out _) && longer.StepNs == 60_000_000_000 && SpinWait.SpinUntil(longer.Poll, 10_000) && Window(86_400, 1500, out var day) && !longer.Poll()
                && longer.GapAt(day, now - 72_000_000_000_000, 0)?.Reason == HistoryGapReason.NoHistory && day!.LastValue.Value is 11 or 77,
                "A window that starts before what was read was not read again from its start.");
            // A read that is on its way while the history is deleted must not bring the deleted values back.
            stored.Reset();
            Require(!Read(out _), "A window was drawn from history that was dropped.");
            var removed = disk.DeleteAll();
            Require(removed.Wait(10_000), "The store of the check did not answer.");
            stored.Reset();
            Require(SpinWait.SpinUntil(stored.Poll, 10_000) && !Read(out _) && SpinWait.SpinUntil(stored.Poll, 10_000) && Read(out var left) && left!.Count == 1 && left.LastValue.Value == 11
                && stored.HasNotice == false, "A window still shows history that was deleted.");

            // A read that fails leaves the window with memory and says so in the place of the legend.
            var broken = new HistoryRanges { Disk = disk, KeyOf = _ => new(HistoryChannel.Primary, 0, 0, new string('x', 40_000), "") };
            broken.Begin(10_800, 900, now);
            HistorySeries? torn = memory;
            Require(!broken.Resolve(ref torn), "A window was drawn before its stored part was read.");
            broken.End();
            Require(SpinWait.SpinUntil(broken.Poll, 10_000), "A failed read was not reported.");
            broken.Begin(10_800, 900, now);
            Require(broken.Resolve(ref torn) && !ReferenceEquals(torn, memory) && torn!.Count == 1 && broken.HasNotice && broken.Notice(first) == Loc.T("Historii z disku se nepodařilo načíst") && broken.Notice(second) is null,
                "A read that failed did not leave the window with memory, or did not say so.");
            broken.End();
            Require(!broken.Poll(), "A failed read was repeated at once.");
            Require(disk.Close(10_000), "The store of the check did not close.");
            disk = null;
        } finally {
            disk?.Close(10_000);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
