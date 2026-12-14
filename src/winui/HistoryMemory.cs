using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What the Prostředky page takes from the memory of the application: the processes of the last minutes and the list of starts and ends.</summary>
internal static class HistoryMemory
{
    /// <summary>How far before the first snapshot of memory a moment still counts as held by it, in milliseconds.</summary>
    internal static long ReachMs => Math.Max(0, MonitorModel.StaleAfterNs / 1_000_000);

    /// <summary>The wall clock, in milliseconds since 1970, at a moment of the monotonic clock; <paramref name="offsetNs"/> is what the two clocks differ by.</summary>
    internal static long WallMs(long monotonicNs, long offsetNs) => HistoryRange.FloorDivide(monotonicNs + offsetNs, 1_000_000);

    /// <summary>The monotonic time of a wall-clock moment, for asking the memory of the application.</summary>
    internal static long MonotonicNs(long wallMs, long offsetNs) => wallMs * 1_000_000 - offsetNs;

    /// <summary>
    /// Which history answers for a moment or a stretch. Memory answers while it holds the start of what was asked, or when the
    /// store cannot be read; anything older is read from the store.
    /// </summary>
    internal static HistoryMomentSource Source(HistoryScope scope, int memoryFrames, long memoryFirstMs, bool diskReadable) =>
        HistoryMoment.Source(scope.StartMs, memoryFrames > 0, memoryFirstMs, ReachMs, diskReadable);

    internal static ProcessHistoryMetric MetricFor(int column) => column switch {
        HistoryProcessLines.ColumnMemory => ProcessHistoryMetric.Memory, HistoryProcessLines.ColumnDisk => ProcessHistoryMetric.Io,
        HistoryProcessLines.ColumnNetwork => ProcessHistoryMetric.Network, _ => ProcessHistoryMetric.Cpu
    };

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;

    /// <summary>One snapshot of a process: the cells show the sample itself, and there is no highest sample to tell.</summary>
    internal static HistoryMemoryRow Row(ProcessHistorySample sample)
    {
        double? Score(ProcessHistoryMetric metric) => Finite(ProcessHistoryRanking.Score(sample, metric));
        return new(sample.Key, sample.Name, new(Score(ProcessHistoryMetric.Cpu), null, Score(ProcessHistoryMetric.Memory), null, Score(ProcessHistoryMetric.Io), null, Score(ProcessHistoryMetric.Network), null), 1);
    }

    /// <summary>A process over a stretch: its averages and highest samples over the snapshots it was kept in.</summary>
    internal static HistoryMemoryRow Row(ProcessHistorySummary summary)
    {
        double? Average(ProcessHistoryMetric metric) => Finite(summary.Average(metric));
        double? Peak(ProcessHistoryMetric metric) => Finite(summary.Peak(metric));
        return new(summary.Last.Key, summary.Last.Name, new(Average(ProcessHistoryMetric.Cpu), Peak(ProcessHistoryMetric.Cpu), Average(ProcessHistoryMetric.Memory), Peak(ProcessHistoryMetric.Memory),
            Average(ProcessHistoryMetric.Io), Peak(ProcessHistoryMetric.Io), Average(ProcessHistoryMetric.Network), Peak(ProcessHistoryMetric.Network)), summary.Samples);
    }

    /// <summary>The processes of a selection of memory: the one snapshot nearest a moment, or every process of the stretch.</summary>
    internal static HistoryMemoryRow[] Rows(ProcessHistorySelection selection)
    {
        if (selection.FrameCount == 0) return [];
        return selection.Point ? [.. selection.CpuRows.Select(Row)] : [.. selection.Summaries.Select(Row)];
    }

    /// <summary>
    /// The answer of memory for a scope. <paramref name="fallback"/> says that it stands in for a store that had nothing; a
    /// selection with no snapshot gives no rows, and the line under the table says so.
    /// </summary>
    internal static HistoryProcessAnswer Answer(HistoryScope scope, ProcessHistorySelection selection, int rank, bool fallback) =>
        new(scope, rank, null, [], false, Rows(selection), fallback, selection.FrameCount);

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long second = 1_000, start = 1_900_000_000_000;
        // A memory that holds the last ten minutes, and the stretch asked for before, across and after them.
        long first = start + 20 * 60 * second, reach = ReachMs;
        Require(reach >= 3000, "The reach of memory before its first snapshot is shorter than the stale limit.");
        HistoryMomentSource Of(long from, long to, int frames = 40, bool disk = true) => Source(new(HistoryScopeMode.Stretch, from, to, true), frames, first, disk);
        Require(Of(first - 30 * 60 * second, first - 20 * 60 * second) == HistoryMomentSource.Disk && Of(first - 5 * 60 * second, first + 5 * 60 * second) == HistoryMomentSource.Disk
            && Of(first - reach, first + 60 * second) == HistoryMomentSource.Memory && Of(first - reach - 1, first + 60 * second) == HistoryMomentSource.Disk
            && Of(first + 60 * second, first + 5 * 60 * second) == HistoryMomentSource.Memory && Of(first + 5 * 60 * second, first + 5 * 60 * second) == HistoryMomentSource.Memory,
            "A range before, across or after what memory covers was not asked of the right history.");
        Require(Of(first - 30 * 60 * second, first - 20 * 60 * second, disk: false) == HistoryMomentSource.Memory && Of(first - 5 * 60 * second, first + 5 * 60 * second, disk: false) == HistoryMomentSource.Memory
            && Of(first, first, frames: 0, disk: true) == HistoryMomentSource.Disk && Of(first, first, frames: 0, disk: false) == HistoryMomentSource.Memory,
            "Without a readable store memory did not answer for every range, or memory with no snapshot did.");
        Require(HistoryMoment.Shown(false, 12) == HistoryMomentSource.Memory && HistoryMoment.Shown(true, 12) == HistoryMomentSource.Disk && HistoryMoment.Shown(false, 0) == HistoryMomentSource.Disk,
            "The memory did not stand in for a store with no frame of the stretch.");
        Require(WallMs(5_000_000_000, 1_900_000_000_000_000_000 - 5_000_000_000) == 1_900_000_000_000 && MonotonicNs(1_900_000_000_000, 1_900_000_000_000_000_000 - 5_000_000_000) == 5_000_000_000
            && WallMs(-1, 0) == -1, "A moment was not turned between the monotonic and the wall clock.");

        // The rows of memory: averages and highest samples of a stretch, one sample of a moment, and what was not measured is not a number.
        var key = new ProcessKey(new(1, 2), 77, GenerationKind.CreationTime, 9);
        ProcessHistorySample Sample(long time, double cpu, ulong working, SampleState state = SampleState.Valid, ProcessNetworkRate? network = null) => new(key, 5, time, 0, "memory.exe", 10,
            new Metric { Value = cpu, State = SampleState.Valid }, working, working / 2, state, new Metric { Value = 4096, State = SampleState.Valid }, new Metric { Value = 8192, State = SampleState.Valid }, false, null, null, network);
        var summary = new ProcessHistorySummary(Sample(1, 10, 100 << 20));
        summary.Add(Sample(1, 10, 100 << 20)); summary.Add(Sample(2, 10, 100 << 20)); summary.Add(Sample(3, 30, 300 << 20, network: new(0, 1000, 1000)));
        var stretch = Row(summary);
        Require(stretch.Key == key && stretch.Name == "memory.exe" && stretch.Samples == 3 && stretch.Values.Cpu is { } average && Math.Abs(average - 50d / 3) < 1e-9 && stretch.Values.CpuPeak == 30
            && stretch.Values.Memory is { } memory && Math.Abs(memory - 500d / 3 * (1 << 20)) < 1 && stretch.Values.MemoryPeak == 300 << 20 && stretch.Values.Disk == 12288 && stretch.Values.DiskPeak == 12288
            && stretch.Values.Network == 1000, "The averages and the highest samples of a stretch were not taken from memory.");
        var late = Row(Sample(3, 20, 5 << 20, SampleState.Stale));
        Require(late.Values.Cpu == 20 && late.Values.Memory is null && late.Values.Network is null && late.Values.CpuPeak is null && late.Samples == 1, "A value that memory did not measure was taken for a number.");
        var line = new HistoryProcessLine(stretch, false, 8UL << 30, true);
        var moment = new HistoryProcessLine(late, true, 0, false);
        Require(line.CpuText == Display.Number(50d / 3, " %", 1) && line.CpuTip.Contains(Display.Number(30, " %", 1), StringComparison.Ordinal) && !line.DiskTip.Contains('≥') && line.NetworkText == Display.Number(1000 / 125000d, " Mb/s", 2)
            && moment.MemoryText == "—" && moment.CpuTip == Loc.T("Hodnota jednoho vzorku z paměti") && line.Key == key, "A row of memory was not written for its cells.");

        // The list of starts and ends at the edges of a stretch, and the time the source covers.
        var now = new DateTime(2031, 6, 10, 12, 0, 0, DateTimeKind.Local);
        var timeline = new ProcessTimeline(_ => "", () => now);
        static ProcessSeen Seen(uint pid, string name, DateTime created)
        {
            ulong stamp = (ulong)created.ToFileTimeUtc();
            return new(new ProcessKey(new(1, 2), pid, GenerationKind.CreationTime, stamp), 4, name, stamp);
        }
        var system = Seen(4, "System", now.AddDays(-1));
        timeline.Observe([system]);
        var seen = new List<ProcessSeen> { system };
        foreach (var (offset, pid) in new[] { (-5, 10u), (0, 11u), (10, 12u), (11, 13u) }) {
            now = new DateTime(2031, 6, 10, 12, 1, 40, DateTimeKind.Local).AddSeconds(offset);
            seen.Add(Seen(pid, "p" + pid + ".exe", now)); timeline.Observe([.. seen]);
        }
        var cache = new Dictionary<(ProcessTimelineEntry, bool), ProcessEventRow>();
        long At(int seconds) => new DateTimeOffset(new DateTime(2031, 6, 10, 12, 1, 40, DateTimeKind.Local).AddSeconds(seconds)).ToUnixTimeMilliseconds();
        string[] Names(long from, long to) => [.. HistoryEvents.Rows(timeline.Entries, from, to, cache).Select(row => row.NameText)];
        // Starts are stamped when the snapshot that first held the process was taken: 12:01:35, 12:01:40, 12:01:50 and 12:01:51.
        Require(Names(At(0), At(10)).SequenceEqual(["p12.exe", "p11.exe"]) && Names(At(0) + 1, At(10) - 1).Length == 0 && Names(At(-5), At(0)).SequenceEqual(["p11.exe", "p10.exe"])
            && Names(At(10), At(11)).SequenceEqual(["p13.exe", "p12.exe"]) && Names(At(11) + 1, At(60)).Length == 0 && Names(At(-60), At(-6)).Length == 0 && Names(At(10), At(0)).Length == 0
            && Names(At(-60), At(60)).Length == 4, "The starts in a stretch were not listed with both of its edges included, or the ends of the stretch were crossed.");
        long since = new DateTimeOffset(timeline.ObservingSince).ToUnixTimeMilliseconds();
        Require(HistoryEvents.Coverage(since - 10_000, since - 1, timeline.ObservingSince) == HistoryEventCoverage.Before && HistoryEvents.Coverage(since - 10_000, since, timeline.ObservingSince) == HistoryEventCoverage.Partial
            && HistoryEvents.Coverage(since, since + 5, timeline.ObservingSince) == HistoryEventCoverage.Inside && HistoryEvents.Coverage(since - 1, since + 5, timeline.ObservingSince) == HistoryEventCoverage.Partial
            && HistoryEvents.Sentence(timeline.ObservingSince).Contains(timeline.ObservingSince.ToString("g", Loc.Culture), StringComparison.Ordinal),
            "The page did not say from when the starts and ends are available, or said it for a stretch that the source covers.");
    }
}

/// <summary>How far the timeline of processes, which has been observing since the application started, reaches into a stretch.</summary>
internal enum HistoryEventCoverage { Inside, Partial, Before }

internal static class HistoryEvents
{
    /// <summary>
    /// The starts and ends of processes between two wall-clock moments, both included, newest first: what the old window of
    /// historical processes listed under a stretch.
    /// </summary>
    internal static List<ProcessEventRow> Rows(IEnumerable<ProcessTimelineEntry> entries, long fromMs, long toMs, Dictionary<(ProcessTimelineEntry, bool), ProcessEventRow> cache)
    {
        var rows = new List<ProcessEventRow>();
        if (toMs < fromMs) return rows;
        var from = DateTimeOffset.FromUnixTimeMilliseconds(fromMs).LocalDateTime;
        var to = DateTimeOffset.FromUnixTimeMilliseconds(toMs).LocalDateTime;
        foreach (var row in ProcessEventRow.Build(entries, ProcessEventFilter.All, "", cache)) if (row.When >= from && row.When <= to) rows.Add(row);
        return rows;
    }

    internal static HistoryEventCoverage Coverage(long fromMs, long toMs, DateTime observingSince)
    {
        long since = new DateTimeOffset(observingSince).ToUnixTimeMilliseconds();
        return toMs < since ? HistoryEventCoverage.Before : fromMs < since ? HistoryEventCoverage.Partial : HistoryEventCoverage.Inside;
    }

    internal static string Sentence(DateTime observingSince) => Loc.F("Spuštěné a ukončené procesy jsou k dispozici od {0}.", observingSince.ToString("g", Loc.Culture));
}
