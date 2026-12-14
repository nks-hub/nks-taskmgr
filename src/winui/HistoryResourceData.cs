using NksTaskMgr.Native;
using Windows.Foundation;

namespace NksTaskMgr.WinUI;

/// <summary>One quantity the store recorded and the page can draw: the identity it is kept under, its name and how its values are written.</summary>
/// <param name="Capacity">The largest value the device can reach, or 0 when it is not known and the scale follows the data.</param>
internal sealed record HistoryChoice(HistorySeriesKey Key, string Title, ChartUnit Unit, uint Color, double Capacity);

/// <summary>Makes the list of quantities of the Prostředky page from the series the store holds and the devices that run now.</summary>
internal static class HistoryChoices
{
    private static int Order(ResourceKind kind) => kind switch { ResourceKind.Cpu => 0, ResourceKind.Memory => 1, ResourceKind.Disk => 2, ResourceKind.Network => 3, ResourceKind.Gpu => 4, _ => 5 };

    /// <summary>
    /// One choice for the main series of every resource, and a second one for the upload of a network adapter or the power of a device. The kind of a
    /// resource is told by the series recorded under it; a device that is not listed now is named by its kind and its place.
    /// </summary>
    internal static HistoryChoice[] Build(IReadOnlyList<NksTaskMgr.Native.HistorySeries> stored, Func<string, (string Title, ResourceKind Kind, double Capacity)?> live)
    {
        var channels = new SortedDictionary<string, HashSet<HistoryChannel>>(StringComparer.Ordinal);
        foreach (var item in stored) {
            if (item.Key.ResourceId is not { Length: > 0 } id) continue;
            if (!channels.TryGetValue(id, out var set)) channels[id] = set = [];
            set.Add(item.Key.Channel);
        }
        var found = new List<(string Id, ResourceKind Kind, string Title)>();
        foreach (var (id, set) in channels) {
            if (!set.Contains(HistoryChannel.Primary)) continue;
            var known = live(id);
            ResourceKind? kind = id == "cpu" ? ResourceKind.Cpu : id == "memory" ? ResourceKind.Memory
                : set.Contains(HistoryChannel.Upload) ? ResourceKind.Network : set.Overlaps([HistoryChannel.DiskRead, HistoryChannel.DiskWrite]) ? ResourceKind.Disk
                : set.Overlaps([HistoryChannel.Dedicated, HistoryChannel.Shared, HistoryChannel.Engine]) ? ResourceKind.Gpu
                : id.StartsWith("battery:", StringComparison.Ordinal) ? ResourceKind.Battery : known?.Kind;
            if (kind is { } resolved) found.Add((id, resolved, known?.Title ?? ""));
        }
        found.Sort((a, b) => Order(a.Kind) != Order(b.Kind) ? Order(a.Kind).CompareTo(Order(b.Kind)) : string.CompareOrdinal(a.Id, b.Id));
        var result = new List<HistoryChoice>(found.Count + 2);
        var perKind = new Dictionary<ResourceKind, int>();
        foreach (var (id, kind, title) in found) {
            int count = found.Count(item => item.Kind == kind), place = perKind[kind] = perKind.GetValueOrDefault(kind) + 1;
            string name = title.Length > 0 ? title : Fallback(kind, count > 1 ? place : 0);
            double capacity = live(id)?.Capacity ?? 0;
            uint color = Display.ResourceColor(kind);
            var unit = kind == ResourceKind.Memory ? ChartUnit.Bytes : kind == ResourceKind.Network ? ChartUnit.BitsPerSecond : ChartUnit.Percent;
            if (kind == ResourceKind.Network) {
                result.Add(new(new(HistoryChannel.Primary, 0, 0, id, ""), Loc.F("{0} – příjem", name), unit, color, capacity));
                if (channels[id].Contains(HistoryChannel.Upload)) result.Add(new(new(HistoryChannel.Upload, 0, 0, id, ""), Loc.F("{0} – odesílání", name), unit, color, capacity));
            } else result.Add(new(new(HistoryChannel.Primary, 0, 0, id, ""), name, unit, color, unit == ChartUnit.Percent ? 100 : capacity));
            // The graphs of Výkon draw these from the same history: the memory of a graphics card and the reading and writing of a disk.
            if (channels[id].Contains(HistoryChannel.Dedicated)) result.Add(new(new(HistoryChannel.Dedicated, 0, 0, id, ""), Loc.F("{0} – vyhrazená paměť", name), ChartUnit.Bytes, color, capacity));
            if (channels[id].Contains(HistoryChannel.Shared)) result.Add(new(new(HistoryChannel.Shared, 0, 0, id, ""), Loc.F("{0} – sdílená paměť", name), ChartUnit.Bytes, color, 0));
            if (channels[id].Contains(HistoryChannel.DiskRead)) result.Add(new(new(HistoryChannel.DiskRead, 0, 0, id, ""), Loc.F("{0} – čtení", name), ChartUnit.BytesPerSecond, color, 0));
            if (channels[id].Contains(HistoryChannel.DiskWrite)) result.Add(new(new(HistoryChannel.DiskWrite, 0, 0, id, ""), Loc.F("{0} – zápis", name), ChartUnit.BytesPerSecond, color, 0));
            // A graphics driver reports its power in percent of the limit of the card, which a short peak can exceed.
            if (channels[id].Contains(HistoryChannel.Power))
                result.Add(new(new(HistoryChannel.Power, 0, 0, id, ""), Loc.F("{0} – příkon", name), kind == ResourceKind.Gpu ? ChartUnit.Percent : ChartUnit.Watts, color, 0));
        }
        return [.. result];
    }

    private static string Fallback(ResourceKind kind, int place) => kind switch {
        ResourceKind.Cpu => "CPU", ResourceKind.Memory => Loc.T("Paměť"),
        ResourceKind.Disk => place == 0 ? Loc.T("Disk") : Loc.F("Disk {0}", place),
        ResourceKind.Network => place == 0 ? Loc.T("Síť") : Loc.F("Síť {0}", place),
        ResourceKind.Battery => place == 0 ? Loc.T("Baterie") : Loc.F("Baterie {0}", place),
        _ => place == 0 ? "GPU" : "GPU " + place
    };
}

/// <summary>The points of one quantity over a window, one per bucket that has a value or a reason for having none. Times are milliseconds since 1970.</summary>
internal sealed class HistoryPoints(long stepMs, long[] times, double[] values, SampleState[] states, double[] peaks, bool[] breaks)
{
    internal static readonly HistoryPoints Empty = new(60_000, [], [], [], [], []);
    internal long StepMs => stepMs;
    internal int Count => times.Length;
    internal long TimeAt(int index) => times[index];
    internal double ValueAt(int index) => values[index];
    internal SampleState StateAt(int index) => states[index];
    /// <summary>The highest sample behind a point; not a number when the point has none.</summary>
    internal double PeakAt(int index) => peaks[index];
    /// <summary>True for a point that no line leads to from the point before it.</summary>
    internal bool BreakAt(int index) => breaks[index];
    internal bool Valid(int index) => states[index] == SampleState.Valid && double.IsFinite(values[index]);

    /// <summary>
    /// Copies what a join produced, with its times turned from nanoseconds to milliseconds. A join that took samples from memory
    /// has its times on the monotonic clock; <paramref name="offsetNs"/> is what turns them into the wall clock.
    /// </summary>
    internal static HistoryPoints From(HistoryJoin join, long stepMs, long offsetNs = 0)
    {
        int count = join.Count;
        var times = new long[count]; var values = new double[count]; var states = new SampleState[count]; var peaks = new double[count]; var breaks = new bool[count];
        for (int i = 0; i < count; ++i) {
            times[i] = HistoryRange.FloorDivide(join.Times[i] + offsetNs, 1_000_000); values[i] = join.Values[i].Value; states[i] = join.Values[i].State; peaks[i] = join.Peaks[i]; breaks[i] = join.Breaks[i];
        }
        return new(stepMs, times, values, states, peaks, breaks);
    }

    /// <summary>The point whose bucket holds the moment, or -1 when the moment lies in a gap or outside the points.</summary>
    internal int IndexAt(long timeMs)
    {
        if (times.Length == 0) return -1;
        int low = 0, high = times.Length - 1;
        while (low < high) {
            int middle = (low + high) / 2;
            if (times[middle] < timeMs) low = middle + 1; else high = middle;
        }
        int best = low;
        if (low > 0 && Math.Abs(times[low - 1] - timeMs) <= Math.Abs(times[low] - timeMs)) best = low - 1;
        return Math.Abs(times[best] - timeMs) <= stepMs / 2 ? best : -1;
    }

    /// <summary>The highest value of the points as the line draws them; 0 when there is none.</summary>
    internal double Maximum()
    {
        double maximum = 0;
        for (int i = 0; i < times.Length; ++i) if (Valid(i)) maximum = Math.Max(maximum, values[i]);
        return maximum;
    }
}

/// <summary>
/// The samples that memory holds of one quantity, oldest first, on the monotonic clock of the graphs. They cover the newest
/// minutes that the store has not written yet, and all there is when it is not readable.
/// </summary>
internal sealed class HistoryLive
{
    internal long[] Times = [];
    internal Metric[] Values = [];
    internal bool[] Breaks = [];
    internal int Count;
    /// <summary>Changes whenever the samples do, so that the points are joined again only then.</summary>
    internal long Revision;
    /// <summary>What turns a time of the monotonic clock into nanoseconds since 1970.</summary>
    internal long OffsetNs;

    /// <summary>Makes the arrays hold at least <paramref name="count"/> samples.</summary>
    internal void Ensure(int count)
    {
        if (Times.Length >= count) return;
        Times = new long[count]; Values = new Metric[count]; Breaks = new bool[count];
    }
}

/// <summary>What the graph draws: the points, the gaps, and the window they are laid out in.</summary>
internal sealed record HistoryPicture(HistoryPoints Points, HistoryGapSegment[] Gaps, long StartMs, long EndMs, long StepMs);

/// <summary>Reads one quantity of the store over a window and keeps it up to date; the picture before stays until the next one can be drawn.</summary>
internal sealed class HistoryCurve(bool withGaps)
{
    private sealed record Loaded(HistorySeriesKey Key, long StepMs, long From, HistoryBucket[] Buckets, HistoryGap[]? Gaps);

    private const long RetryMs = 30_000, GapsEveryMs = 60_000;
    private readonly HistoryJoin join = new();
    private HistorySeriesKey? key;
    private HistoryGrid grid;
    private HistoryStored? stored;
    private HistoryGap[] gaps = [];
    private Task<Loaded>? pending;
    private HistoryPoints? points;
    private HistoryGapSegment[] segments = [];
    private (long Revision, HistoryGrid Grid, long LiveRevision, long Offset, bool MemoryOnly) pointsFor;
    private HistoryPicture? last;
    private long revision, loadedAtMs, gapsAtMs, failedAtMs;
    private int resets, pendingResets;

    /// <summary>True after a read that failed, until a later one succeeds.</summary>
    internal bool Failed { get; private set; }
    internal HistorySeriesKey? Key => key;
    internal HistoryGrid Grid => grid;
    internal bool Reading => pending is not null;

    /// <summary>How often the newest part of a window is read again: once per bucket, between five seconds and a minute.</summary>
    internal static long RefreshMs(long stepMs) => Math.Clamp(stepMs, 5_000, 60_000);

    /// <summary>Asks for a quantity over a grid. Another quantity drops the picture; another grid keeps it until the reading for it is in.</summary>
    internal void Want(HistorySeriesKey? wanted, in HistoryGrid next)
    {
        if (!Nullable.Equals(wanted, key)) {
            key = wanted; stored = null; gaps = []; last = null; points = null; ++revision; loadedAtMs = 0; Failed = false;
        }
        grid = next;
    }

    /// <summary>Reads again what the window shows, as F5 asks; the picture drawn stays until the new one is in.</summary>
    internal void Invalidate()
    {
        stored = null; gaps = []; points = null; ++revision; loadedAtMs = 0; Failed = false;
    }

    /// <summary>Forgets what was read, after the stored history was deleted; a read that is on its way is not taken in.</summary>
    internal void Reset()
    {
        stored = null; gaps = []; last = null; points = null; ++revision; ++resets; loadedAtMs = 0; Failed = false;
    }

    /// <summary>Takes in what the worker has read and asks for what the picture lacks. True when the picture has something new to draw.</summary>
    internal bool Pump(HistoryDisk? disk, long nowMs)
    {
        bool changed = false;
        if (pending is { IsCompleted: true } done) {
            pending = null;
            if (done.IsFaulted) {
                // Observed here, so that the failure of a read never surfaces as an unobserved task exception.
                _ = done.Exception;
                Failed = true; failedAtMs = nowMs; changed = true;
            } else if (!done.IsCanceled && done.Result is { } loaded && pendingResets == resets && Nullable.Equals(loaded.Key, key) && loaded.StepMs == grid.StepMs) {
                stored = HistoryStored.Splice(stored, loaded.StepMs, grid.First, grid.Count, loaded.From, loaded.Buckets);
                if (loaded.Gaps is not null) { gaps = loaded.Gaps; gapsAtMs = nowMs; }
                Failed = false; loadedAtMs = nowMs; ++revision; changed = true;
            }
        }
        if (pending is not null || key is not { } wanted || disk is null || !disk.State.Readable || Failed && Math.Abs(nowMs - failedAtMs) < RetryMs) return changed;
        bool covers = stored is not null && stored.Covers(grid);
        long from;
        if (!covers) from = grid.First;
        // A window that reaches the present has an unfinished newest bucket; the newest part of it is read again.
        else if (grid.ToMs > nowMs && Math.Abs(nowMs - loadedAtMs) >= RefreshMs(grid.StepMs)) from = Math.Max(grid.First, stored!.End - 2);
        else return changed;
        long step = grid.StepMs, windowFrom = grid.FromMs, windowTo = grid.ToMs;
        int count = (int)(grid.First + grid.Count - from);
        if (count <= 0) return changed;
        bool readGaps = withGaps && (from == grid.First || Math.Abs(nowMs - gapsAtMs) >= GapsEveryMs);
        long start = from;
        pendingResets = resets;
        pending = disk.Run(store => {
            var buckets = new HistoryBucket[count];
            store.ReadSeriesSet([wanted], start * step, (start + count) * step, buckets);
            return new Loaded(wanted, step, start, buckets, readGaps ? store.ReadGaps(windowFrom, windowTo, step, NativeHistoryStore.MaximumGaps, out _) : null);
        });
        return changed;
    }

    /// <summary>
    /// The picture of the window [startMs, endMs). The points join the buckets of the store with the samples memory holds, so that
    /// the newest minutes, which are not written yet, are drawn too. With <paramref name="memoryOnly"/> (a store that cannot be read,
    /// or a read that failed) memory alone is drawn. While the buckets that cover the grid are not in, the last picture drawn is
    /// returned unchanged, with the window it was drawn for; null before there is one.
    /// </summary>
    internal HistoryPicture? Picture(long startMs, long endMs, long nowMs, HistoryLive? live = null, bool memoryOnly = false)
    {
        if (!memoryOnly && (stored is null || !stored.Covers(grid))) return last;
        if (memoryOnly && (live is null || key is null)) return last;
        long liveRevision = live?.Revision ?? 0, offset = live?.OffsetNs ?? 0;
        if (points is null || pointsFor != (revision, grid, liveRevision, offset, memoryOnly)) {
            int count = live?.Count ?? 0;
            join.Run(grid, memoryOnly ? null : stored, live is null ? [] : live.Times.AsSpan(0, count), live is null ? [] : live.Values.AsSpan(0, count), live is null ? [] : live.Breaks.AsSpan(0, count), offset);
            points = HistoryPoints.From(join, grid.StepMs, offset);
            var marked = new List<HistoryGapSegment>();
            if (withGaps && !memoryOnly) HistoryGaps.Segments(gaps, grid, join.Filled.AsSpan(0, grid.Count), nowMs, marked);
            segments = [.. marked]; pointsFor = (revision, grid, liveRevision, offset, memoryOnly);
        }
        return last = new HistoryPicture(points, segments, startMs, endMs, grid.StepMs);
    }
}

/// <summary>What the Prostředky page says instead of its content when the history on disk has nothing to show.</summary>
internal static class HistoryResourcesNotice
{
    /// <summary>
    /// One sentence for a launch that does not open the store, a store that is being opened or cannot be, and one that holds
    /// nothing, with the reason when recording is off or failing; null when there is a history to draw.
    /// </summary>
    internal static string? Of(HistoryDiskState state) =>
        state.Stage is HistoryDiskStage.Absent or HistoryDiskStage.Opening || !state.Readable || state.Info.Days == 0 || state.Info.Bytes == 0 ? state.Text() : null;
}

/// <summary>The geometry of a line and of the area under it.</summary>
internal static class HistoryShape
{
    /// <summary>
    /// The outline of the points in a plot that shows [startMs, endMs) over <paramref name="width"/> by <paramref name="height"/>.
    /// A point without a value, or a break, ends the figure: a gap is neither a zero nor crossed by a line. A bucket alone between
    /// two gaps is drawn as a short stroke, so that it can be seen.
    /// </summary>
    internal static GraphShape Build(HistoryPoints points, long startMs, long endMs, double width, double height, double maximum, bool fill)
    {
        var figures = new List<GraphShape.Figure>();
        if (!(width > 0) || !(height > 0) || !(maximum > 0) || !double.IsFinite(width + height + maximum) || endMs <= startMs) return new GraphShape(figures);
        double span = endMs - startMs;
        var run = new List<Point>();
        bool open = false;
        Point first = default, last = default;
        void Close()
        {
            if (!open) return;
            open = false;
            if (run.Count == 1 && !fill) run.Add(new Point(run[0].X + 1.5, run[0].Y));
            if (fill) { if (run.Count == 1) run.Add(new Point(run[0].X + 1.5, run[0].Y)); run.Add(new Point(run[^1].X, height)); }
            figures.Add(new GraphShape.Figure(fill ? new Point(first.X, height) : first, fill ? run.ToArray() : run.Skip(1).ToArray(), fill));
            run.Clear();
        }
        for (int i = 0; i < points.Count; ++i) {
            long time = points.TimeAt(i);
            if (time < startMs - points.StepMs || time > endMs + points.StepMs) { if (time > endMs + points.StepMs) break; continue; }
            bool usable = points.Valid(i);
            if (points.BreakAt(i) || !usable) Close();
            if (!usable) continue;
            last = new Point((time - startMs) / span * width, height * (1 - Math.Clamp(points.ValueAt(i) / maximum, 0, 1)));
            if (!open) { open = true; first = last; run.Clear(); }
            run.Add(last);
        }
        Close();
        return new GraphShape(figures);
    }
}

/// <summary>Values of the graph written in their unit, and the line that names the value under the pointer.</summary>
internal static class HistoryReadout
{
    /// <summary>A value in its unit; larger values move to the larger prefix that the scale of the axis calls for.</summary>
    internal static string Format(double value, ChartUnit unit, double scale)
    {
        return Display.ChartValue(value, unit, scale);
    }

    /// <summary>
    /// The average and the highest sample of a stretch, for the line over the graph; empty when nothing was recorded in it.
    /// </summary>
    internal static string Stretch(HistoryPicture? picture, long startMs, long endMs, ChartUnit unit)
    {
        if (picture is null) return "";
        var points = picture.Points;
        double sum = 0, peak = 0; int count = 0;
        for (int i = 0; i < points.Count; ++i) {
            if (points.TimeAt(i) < startMs - picture.StepMs / 2 || points.TimeAt(i) > endMs + picture.StepMs / 2 || !points.Valid(i)) continue;
            double value = points.ValueAt(i), highest = points.PeakAt(i);
            sum += value; peak = Math.Max(peak, double.IsFinite(highest) ? Math.Max(value, highest) : value); ++count;
        }
        return count == 0 ? "" : Loc.F("Ve výběru Ø {0} · max {1}", Format(sum / count, unit, sum / count), Format(peak, unit, peak));
    }

    /// <summary>
    /// What stands at a moment: the value of its bucket, or when there is none the reason that nothing was recorded; with the
    /// newest point when no moment is given. Empty before the first picture.
    /// </summary>
    internal static string Describe(HistoryPicture? picture, long? timeMs, long nowMs, ChartUnit unit)
    {
        if (picture is null) return "";
        var points = picture.Points;
        bool seconds = picture.StepMs < 60_000;
        int index = timeMs is { } at ? points.IndexAt(at) : points.Count - 1;
        if (index >= 0) {
            // The prefix follows the value itself: a small value on a scale of gigabytes must not read as zero.
            string value = points.Valid(index) ? Format(points.ValueAt(index), unit, points.ValueAt(index)) : Loc.T("Nedostupné");
            return value + "  ·  " + HistoryRange.Moment(points.TimeAt(index), nowMs, seconds);
        }
        if (timeMs is not { } moment) return Loc.T("Bez záznamu");
        string reason = HistoryGaps.At([.. picture.Gaps], moment, picture.StepMs / 2) is { } gap ? HistoryGaps.Reason(gap.Reason) : Loc.T("Bez záznamu");
        return reason + "  ·  " + HistoryRange.Moment(moment, nowMs, seconds);
    }
}
