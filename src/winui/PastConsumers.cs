using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Picks and words the processes of a pinned time for the cards under the graphs of Výkon.</summary>
internal static class PastConsumers
{
    internal const int Count = 3;

    /// <summary>The busiest processes of an answer by the quantity of the graph; one that did nothing then, or was not measured, is left out.</summary>
    internal static HistoryProcessLine[] Pick(HistoryProcessAnswer? answer, int column)
    {
        if (answer is null) return [];
        var lines = answer.Rows is { } rows ? HistoryProcessLines.Build(rows, answer.Scope.Moment, 0, false)
            : answer.Result is { } result ? HistoryProcessLines.Build(result, answer.Scope.Moment, 0, false) : [];
        return [.. HistoryProcessLines.Sort(lines.Where(line => line.Key.Pid != 0 && Value(line, column) > 0), column, true).Take(Count)];
    }

    internal static double Value(HistoryProcessLine line, int column) => column switch {
        HistoryProcessLines.ColumnMemory => line.MemoryValue, HistoryProcessLines.ColumnDisk => line.DiskValue, HistoryProcessLines.ColumnNetwork => line.NetworkValue, _ => line.CpuValue
    };

    internal static string Text(HistoryProcessLine line, int column) => column switch {
        HistoryProcessLines.ColumnMemory => line.MemoryText, HistoryProcessLines.ColumnDisk => line.DiskText, HistoryProcessLines.ColumnNetwork => line.NetworkText, _ => line.CpuText
    };

    /// <summary>The time of the pin: a moment to the second, a stretch by its two ends, with seconds when it is shorter than ten minutes.</summary>
    internal static string Time(HistoryScope scope, long nowMs)
    {
        if (scope.Moment) return HistoryRange.Moment(scope.StartMs, nowMs, true);
        bool seconds = scope.EndMs - scope.StartMs < 600_000;
        return HistoryRange.Moment(scope.StartMs, nowMs, seconds) + " – " + HistoryRange.Moment(scope.EndMs, nowMs, seconds);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistoryMemoryRow Row(uint pid, double? cpu, double? memory, double? disk) =>
            new(new ProcessKey(new(1, 2), pid, GenerationKind.CreationTime, pid + 1), "p" + pid + ".exe", new(cpu, null, memory, null, disk, null, null, null), 1);
        var scope = new HistoryScope(HistoryScopeMode.Moment, 1_900_000_000_000, 1_900_000_000_000, true);
        var answer = new HistoryProcessAnswer(scope, HistoryProcessReader.RankCpu, null, [], false,
            [Row(0, 90, 1, 1), Row(10, 5, 400, null), Row(11, 40, 100, 0), Row(12, 0, 300, 9), Row(13, null, 200, 2), Row(14, 7, 50, 1)], false, 1);
        uint[] Pids(int column) => [.. Pick(answer, column).Select(line => line.Key.Pid)];
        Require(Pids(HistoryProcessLines.ColumnCpu).SequenceEqual([11u, 14u, 10u]) && Pids(HistoryProcessLines.ColumnMemory).SequenceEqual([10u, 12u, 13u])
            && Pids(HistoryProcessLines.ColumnDisk).SequenceEqual([12u, 13u, 14u]) && Pids(HistoryProcessLines.ColumnNetwork).Length == 0,
            "The processes of a pinned time were not the busiest of it, or one that did nothing then was among them.");
        // The graphs give way to the rest of the page, not below six tenths, and take spare room up to half more; the same room gives the same height.
        Require(MainWindow.PlotScale(600, 300, 300) == 1 && MainWindow.PlotScale(900, 300, 300) == 1.5 && Math.Abs(MainWindow.PlotScale(540, 300, 300) - .8) < 1e-9 && MainWindow.PlotScale(200, 300, 300) == .6
            && MainWindow.CorePlotHeight(250, 2) == 105 && MainWindow.CorePlotHeight(250, 8) == 52, "The graphs do not leave room for the rest of the page.");
        Require(Pick(null, HistoryProcessLines.ColumnCpu).Length == 0 && Pick(new(scope, 0, null, [], true), HistoryProcessLines.ColumnCpu).Length == 0, "A time without a record offered processes.");
        var first = Pick(answer, HistoryProcessLines.ColumnMemory)[0];
        Require(Text(first, HistoryProcessLines.ColumnMemory) == first.MemoryText && Text(first, HistoryProcessLines.ColumnCpu) == first.CpuText, "The value of a card is not the one its graph shows.");
        var brief = new HistoryScope(HistoryScopeMode.Stretch, scope.StartMs, scope.StartMs + 20_000, true);
        Require(Time(scope, scope.StartMs) == HistoryRange.Moment(scope.StartMs, scope.StartMs, true) && Time(brief, scope.StartMs).Split(" – ") is [var from, var to] && from != to
            && Time(brief with { EndMs = scope.StartMs + 3_600_000 }, scope.StartMs).Length < Time(brief, scope.StartMs).Length, "The time of a pin was not worded.");
    }
}

public sealed partial class MainWindow
{
    private readonly HistoryProcessReader pastConsumersReader = new();
    private (HistoryScope Scope, int Rank, HistoryProcessAnswer Answer)? pastConsumers;

    /// <summary>The moment pinned in the graphs, or the stretch selected in them, on the wall clock; null while they show the present.</summary>
    private HistoryScope? PinnedScope()
    {
        if (performanceTimeline.Interval is { } interval) {
            var (from, to) = PinnedWall(interval.StartNs, interval.EndNs);
            return new(HistoryScopeMode.Stretch, from, to, true);
        }
        if (performanceTimeline.State is not { IsPinned: true, CursorTimeNs: { } time }) return null;
        long at = PinnedWall(time, time).From;
        return new(HistoryScopeMode.Moment, at, at, true);
    }

    /// <summary>
    /// What ran at the pinned time, from memory while it reaches there and otherwise from the store, read on its worker; null while that
    /// read is running. An answer is kept as long as the pin and the quantity stay.
    /// </summary>
    private HistoryProcessAnswer? PastConsumersFor(HistoryScope scope, int column)
    {
        int rank = HistoryProcessLines.RankFor(column);
        if (pastConsumers is { } kept && kept.Scope == scope && kept.Rank == rank) return kept.Answer;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), offsetNs = now * 1_000_000 - NativeMonitor.MonotonicNowNs;
        var disk = historyDisk;
        var selection = model.SelectProcessHistory(HistoryMemory.MonotonicNs(scope.StartMs, offsetNs), HistoryMemory.MonotonicNs(scope.EndMs, offsetNs));
        long firstMs = selection.RetainedFrames > 0 ? HistoryMemory.WallMs(selection.FirstRetainedNs, offsetNs) : 0;
        if (HistoryMemory.Source(scope, selection.RetainedFrames, firstMs, disk is { State.Readable: true }) == HistoryMomentSource.Memory) {
            pastConsumersReader.Stop();
            var answer = HistoryMemory.Answer(scope, selection, rank, false);
            // A time pinned at the newest edge can be ahead of the snapshot that will hold it, so an empty answer is asked again.
            if (selection.FrameCount > 0) pastConsumers = (scope, rank, answer);
            return answer;
        }
        pastConsumersReader.Want(scope, Math.Max(60_000, rangeSeconds * 1000L / 200), rank, false);
        pastConsumersReader.Pump(disk, now);
        if (pastConsumersReader.Reading || pastConsumersReader.Answer is not { } read) return null;
        if ((read.Failed || read.Result is null) && selection.FrameCount > 0) read = HistoryMemory.Answer(scope, selection, rank, !read.Failed);
        pastConsumers = (scope, rank, read);
        return read;
    }

    /// <summary>Opens the process of a card: in Procesy while it runs, otherwise in Historie at the time the card belongs to.</summary>
    private void OpenPastConsumer(ProcessKey key)
    {
        if (model.Processes.FirstOrDefault(row => row.Key == key && !row.Ended) is { } row) RevealProcess(row);
        else OpenHistoricalProcesses();
    }
}
