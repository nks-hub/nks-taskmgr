using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MonitorModel
{
    private readonly ProcessHistoryStore processHistory = new();
    private readonly HistoryProcessSample[] storedProcesses = new HistoryProcessSample[ProcessHistoryRanking.PerMetric * 4];

    /// <summary>The history on disk that gets the processes of every refresh; null while nothing is to be stored.</summary>
    internal HistoryDisk? HistoryDisk { get; set; }

    /// <summary>Lets the sampling threads of the monitor feed the resource series into the store. Touches no disk.</summary>
    internal void AttachHistoryStore(NativeHistoryStore store) => store.AttachTo(monitor);
    internal void DetachHistoryStore() => NativeHistoryStore.Detach(monitor);

    internal void CaptureProcessHistory()
    {
        long before = processHistory.LastTime;
        var chosen = processHistory.Capture(ProcessTime, ProcessWallTimeUnixNs, processRevision, processes.Values,
            measurementsAvailable ? processMeasurements.ProcessCpu : null, measurementsAvailable ? processMeasurements.ProcessIo : null);
        if (chosen is null || HistoryDisk is not { } disk) return;
        disk.Submit(storedProcesses.AsSpan(0, FillStoredProcesses(chosen, storedProcesses)), CoveredMs(before, ProcessTime, NativeMonitor.MonotonicNowNs));
    }

    /// <summary>
    /// The time up to now whose middle is the middle of the interval between two process snapshots: the interval itself and
    /// twice the age of the newer one. 0 without an earlier snapshot, or with one so old that its rates say little.
    /// </summary>
    internal static uint CoveredMs(long beforeNs, long timeNs, long nowNs)
    {
        if (beforeNs <= 0 || timeNs <= beforeNs || timeNs - beforeNs > LongestIntervalNs) return 0;
        return (uint)((timeNs - beforeNs + 2 * Math.Clamp(nowNs - timeNs, 0, LongestIntervalNs)) / 1_000_000);
    }

    /// <summary>Two snapshots further apart than this have a pause between them; a resting window takes one every five seconds.</summary>
    internal const long LongestIntervalNs = 15_000_000_000;

    /// <summary>
    /// Turns the rows the in-memory history kept into samples for the store, with the same metrics. A stale row is left
    /// out, and a metric without a value keeps its bit clear, so nothing that was not measured is stored as zero.
    /// </summary>
    internal static int FillStoredProcesses(ReadOnlySpan<ProcessRow> rows, Span<HistoryProcessSample> samples)
    {
        static bool Valid(Metric metric) => metric.State == SampleState.Valid && double.IsFinite(metric.Value) && metric.Value >= 0;
        int count = 0;
        foreach (var row in rows) {
            if (row.Stale || count == samples.Length) continue;
            ref var sample = ref samples[count++];
            sample = new() { Identity = new(row.Key.Boot, row.Key.Pid, row.Key.Kind, row.Key.Generation), Name = row.Name,
                ValidMask = 1u << HistoryDisk.WorkingSet | 1u << HistoryDisk.PrivateBytes };
            sample.Values[HistoryDisk.WorkingSet] = row.WorkingBytes; sample.Values[HistoryDisk.PrivateBytes] = row.PrivateBytes;
            if (Valid(row.Cpu)) { sample.ValidMask |= 1u << HistoryDisk.Cpu; sample.Values[HistoryDisk.Cpu] = row.Cpu.Value; }
            if (Valid(row.ReadIo)) { sample.ValidMask |= 1u << HistoryDisk.Read; sample.Values[HistoryDisk.Read] = row.ReadIo.Value; }
            if (Valid(row.WriteIo)) { sample.ValidMask |= 1u << HistoryDisk.Write; sample.Values[HistoryDisk.Write] = row.WriteIo.Value; }
            if (row.NetworkRate is { } network && double.IsFinite(network.PerSecond)) { sample.ValidMask |= 1u << HistoryDisk.Network; sample.Values[HistoryDisk.Network] = network.PerSecond; }
        }
        return count;
    }

    internal ProcessHistorySelection SelectProcessHistory(long startNs, long endNs) => processHistory.Select(startNs, endNs);
}

internal sealed class ProcessHistoryStore
{
    private const long MaximumAgeNs = 600_000_000_000, MaximumBytes = 4 * 1024 * 1024 - 196608, RowBytes = 768, FrameBytes = 256;
    private const int MaximumRows = 8192;
    private sealed record Frame(long Time, long WallTime, ulong Revision, int OriginalCount, ProcessHistorySample[] Rows, bool Gap, ulong? MissingFrames);
    private readonly LinkedList<Frame> frames = new();
    private long lastTime, bytes;
    private ulong lastRevision, evictedFrames, evictedRows, pendingDropped;
    private int rowCount;

    internal void AddDropped(ulong count) => pendingDropped += count;

    /// <summary>The time of the newest snapshot kept; 0 before the first.</summary>
    internal long LastTime => lastTime;

    /// <summary>Keeps the snapshot of a new process frame and returns the rows it kept; null when the frame is not new.</summary>
    internal ProcessRow[]? Capture(long time, long wallTime, ulong revision, IReadOnlyCollection<ProcessRow> source, MeasurementMetadata? cpu, MeasurementMetadata? io)
    {
        if (time <= 0 || time <= lastTime) return null;
        ulong? missing = lastRevision != 0 && revision > lastRevision ? revision - lastRevision - 1 + pendingDropped : null;
        bool gap = lastTime != 0 && (time - lastTime > MonitorModel.StaleAfterNs || missing > 0 || pendingDropped > 0 || revision != 0 && lastRevision != 0 && revision <= lastRevision);
        bool late = NativeMonitor.MonotonicNowNs - time > MonitorModel.StaleAfterNs;
        var chosen = ProcessHistoryRanking.Pick(source);
        var rows = new ProcessHistorySample[chosen.Length];
        for (int i = 0; i < chosen.Length; ++i) {
            var row = chosen[i]; int length = Math.Min(row.Name.Length, 96);
            if (length > 0 && length < row.Name.Length && char.IsHighSurrogate(row.Name[length - 1])) --length;
            string name = row.Name[..length].Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            rows[i] = new(row.Key, row.Created100ns, time, wallTime, name, row.Name.Length, row.Cpu, row.WorkingBytes, row.PrivateBytes,
                row.Stale ? SampleState.Stale : SampleState.Valid, row.ReadIo, row.WriteIo, late || row.Stale, cpu, io,
                row.Stale ? null : row.NetworkRate, row.Network.Partial);
        }
        frames.AddLast(new Frame(time, wallTime, revision, source.Count, rows, gap, missing));
        bytes += FrameBytes + RowBytes * rows.Length; rowCount += rows.Length; lastTime = time; lastRevision = revision; pendingDropped = 0;
        while (frames.First is { } first && (bytes > MaximumBytes || rowCount > MaximumRows || time - first.Value.Time > MaximumAgeNs)) {
            bytes -= FrameBytes + RowBytes * first.Value.Rows.Length; rowCount -= first.Value.Rows.Length;
            ++evictedFrames; evictedRows += (ulong)first.Value.Rows.Length; frames.RemoveFirst();
        }
        return chosen;
    }

    internal ProcessHistorySelection Select(long start, long end)
    {
        if (end < start) (start, end) = (end, start);
        bool point = start == end; long first = frames.First?.Value.Time ?? 0, last = frames.Last?.Value.Time ?? 0;
        Frame? nearest = null;
        long firstSpacing = frames.First?.Next is { } next ? next.Value.Time - first : 0;
        long lastSpacing = frames.Last?.Previous is { } before ? last - before.Value.Time : 0;
        bool nearBounds = start > 0 && first > 0 && (start >= first && start <= last
            || start < first && first - start <= Math.Min(firstSpacing, MonitorModel.StaleAfterNs)
            || start > last && start - last <= Math.Min(lastSpacing, MonitorModel.StaleAfterNs));
        if (point && nearBounds) {
            // The rates of a snapshot were measured up to its time, so the first one at or after the moment describes it; the
            // nearest one is taken where that is missing or does not reach back to the moment.
            long earlier = 0;
            foreach (var frame in frames) {
                if (nearest is null || Math.Abs(frame.Time - start) < Math.Abs(nearest.Time - start)) nearest = frame;
                if (frame.Time >= start) { if (earlier != 0 && frame.Time - earlier <= MonitorModel.LongestIntervalNs) nearest = frame; break; }
                earlier = frame.Time;
            }
        }
        var cpu = new List<ProcessHistorySample>(64); var memory = new List<ProcessHistorySample>(64); var io = new List<ProcessHistorySample>(64);
        var network = new List<ProcessHistorySample>(64);
        var summaries = new Dictionary<(ProcessKey, ulong, long), ProcessHistorySummary>();
        var gaps = new List<ProcessHistoryGap>(32); int count = 0, gapCount = 0, minOriginal = int.MaxValue, maxOriginal = 0;
        long original = 0, stored = 0, firstSelected = 0, lastSelected = 0, firstWall = 0, lastWall = 0;
        ulong missing = 0; bool unknown = false; Frame? previous = null;
        foreach (var frame in frames) {
            bool selected = point ? ReferenceEquals(frame, nearest) : frame.Time >= start && frame.Time <= end;
            bool cursorInGap = point && frame.Gap && previous is not null && start > previous.Time && start < frame.Time;
            if ((selected || cursorInGap) && frame.Gap && previous is not null) {
                ++gapCount; if (gaps.Count < 32) gaps.Add(new(previous.Time, frame.Time, frame.MissingFrames));
            }
            if (cursorInGap && !selected) missing += frame.MissingFrames ?? 0;
            if (selected) {
                if (count++ == 0) { firstSelected = frame.Time; firstWall = frame.WallTime; }
                lastSelected = frame.Time; lastWall = frame.WallTime; original += frame.OriginalCount; stored += frame.Rows.Length;
                minOriginal = Math.Min(minOriginal, frame.OriginalCount); maxOriginal = Math.Max(maxOriginal, frame.OriginalCount);
                unknown |= frame.Revision == 0 || frame.MissingFrames is null;
                missing += frame.MissingFrames ?? 0;
                foreach (var row in frame.Rows) {
                    if (point) { cpu.Add(row); memory.Add(row); io.Add(row); if (row.Network is not null) network.Add(row); continue; }
                    // Without a verified generation the same PID may be a different lifetime, so such rows are never merged.
                    bool verified = !row.Key.Boot.IsEmpty && row.Key.Generation != 0 && row.Created100ns != 0 && row.Key.Kind is GenerationKind.CreationTime or GenerationKind.SequenceNumber;
                    var identity = (row.Key, row.Created100ns, verified ? 0 : row.TimeNs);
                    if (!summaries.TryGetValue(identity, out var summary)) summaries.Add(identity, summary = new(row));
                    summary.Add(row);
                }
            }
            previous = frame;
        }
        if (point) {
            cpu.Sort((a, b) => ProcessHistoryRanking.Score(b, ProcessHistoryMetric.Cpu).CompareTo(ProcessHistoryRanking.Score(a, ProcessHistoryMetric.Cpu)));
            memory.Sort((a, b) => b.WorkingBytes.CompareTo(a.WorkingBytes));
            io.Sort((a, b) => ProcessHistoryRanking.Score(b, ProcessHistoryMetric.Io).CompareTo(ProcessHistoryRanking.Score(a, ProcessHistoryMetric.Io)));
            network.Sort((a, b) => ProcessHistoryRanking.Score(b, ProcessHistoryMetric.Network).CompareTo(ProcessHistoryRanking.Score(a, ProcessHistoryMetric.Network)));
        }
        string notice = count == 0 ? point ? Loc.T("Pro zvolený čas není uchovaný žádný snímek procesů.") : Loc.T("Ve zvoleném úseku není uchovaný žádný snímek procesů.")
            : point ? Loc.T("Nejbližší skutečně uchovaný snímek procesů; hodnoty nebyly dopočítané ke kurzoru.")
            : Loc.T("Průměr a maximum počítáme jen z uložených vzorků. Hodnoty mimo ně neznáme.");
        return new(start, end, first, last, firstSelected, lastSelected, firstWall, lastWall, count, original, stored,
            count == 0 ? 0 : minOriginal, maxOriginal, gapCount, missing, unknown, frames.Count, rowCount, bytes + 196608,
            evictedFrames, evictedRows, nearest is null ? 0 : nearest.Time - start, gaps.AsReadOnly(), cpu.AsReadOnly(), memory.AsReadOnly(), io.AsReadOnly(), network.AsReadOnly(), summaries.Values.ToArray(), notice);
    }
}
