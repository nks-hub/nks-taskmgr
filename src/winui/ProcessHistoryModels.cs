using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal enum ProcessHistoryMetric { Cpu, Memory, Io, Network }
internal sealed record ProcessHistorySample(ProcessKey Key, ulong Created100ns, long TimeNs, long WallTimeUnixNs, string Name,
    int OriginalNameLength, Metric Cpu, ulong WorkingBytes, ulong PrivateBytes, SampleState MemoryState, Metric ReadIo, Metric WriteIo,
    bool Late, MeasurementMetadata? CpuContext, MeasurementMetadata? IoContext, ProcessNetworkRate? Network = null, bool NetworkPartial = false);
internal sealed record ProcessHistoryGap(long BeforeNs, long AfterNs, ulong? MissingDeliveryRevisions);
internal sealed record ProcessHistorySelection(long RequestedStartNs, long RequestedEndNs, long FirstRetainedNs, long LastRetainedNs,
    long FirstSelectedNs, long LastSelectedNs, long FirstWallTimeUnixNs, long LastWallTimeUnixNs, int FrameCount, long OriginalRows,
    long StoredRows, int MinimumOriginalCount, int MaximumOriginalCount, int GapCount, ulong KnownMissingRevisions, bool DeliverySequenceUnknown,
    int RetainedFrames, int RetainedRows, long AccountedBytes, ulong EvictedFrames, ulong EvictedRows, long PointOffsetNs,
    IReadOnlyList<ProcessHistoryGap> Gaps, IReadOnlyList<ProcessHistorySample> CpuRows, IReadOnlyList<ProcessHistorySample> MemoryRows,
    IReadOnlyList<ProcessHistorySample> IoRows, IReadOnlyList<ProcessHistorySample> NetworkRows, IReadOnlyList<ProcessHistorySummary> Summaries, string Notice)
{
    internal bool Point => RequestedStartNs == RequestedEndNs;
    internal IReadOnlyList<ProcessHistorySample> Rows(ProcessHistoryMetric metric) => metric switch {
        ProcessHistoryMetric.Memory => MemoryRows, ProcessHistoryMetric.Io => IoRows, ProcessHistoryMetric.Network => NetworkRows, _ => CpuRows };
}

/// <summary>One process lifetime over a selected interval, aggregated from its retained samples only.</summary>
internal sealed class ProcessHistorySummary(ProcessHistorySample first)
{
    private const int Metrics = 4;
    private readonly double[] sum = new double[Metrics], peak = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
    private readonly int[] valid = new int[Metrics];
    internal ProcessHistorySample First { get; } = first;
    internal ProcessHistorySample Last { get; private set; } = first;
    internal int Samples { get; private set; }
    internal void Add(ProcessHistorySample sample)
    {
        Last = sample; ++Samples;
        for (int i = 0; i < Metrics; ++i) {
            double value = ProcessHistoryRanking.Score(sample, (ProcessHistoryMetric)i);
            if (!double.IsFinite(value)) continue;
            sum[i] += value; ++valid[i]; peak[i] = Math.Max(peak[i], value);
        }
    }
    /// <summary>Sum of valid retained values; ranks lifetimes by what they used across the interval.</summary>
    internal double Total(ProcessHistoryMetric metric) => valid[(int)metric] == 0 ? double.NegativeInfinity : sum[(int)metric];
    internal double Average(ProcessHistoryMetric metric) => valid[(int)metric] == 0 ? double.NaN : sum[(int)metric] / valid[(int)metric];
    internal double Peak(ProcessHistoryMetric metric) => valid[(int)metric] == 0 ? double.NaN : peak[(int)metric];
}

public sealed partial class ProcessHistoryRow
{
    /// <summary>The sample from memory behind the row; null for a row read from the history on disk.</summary>
    internal ProcessHistorySample? Sample { get; }
    internal ProcessHistorySummary? Summary { get; }
    /// <summary>The record from the history on disk behind the row, with the metrics its values are listed by.</summary>
    internal HistoryProcessRecord? Stored { get; }
    internal ushort[] StoredMetrics { get; } = [];

    /// <summary>
    /// A process read from the history on disk: for a moment its averages over one frame, for a stretch its averages and
    /// highest samples. Read and write are stored apart, so the highest I/O is a lower bound: the larger of the two.
    /// </summary>
    internal ProcessHistoryRow(HistoryProcessRecord record, ushort[] metrics, bool point, string time)
    {
        Stored = record; StoredMetrics = metrics; NameText = record.Name; PidText = record.Identity.Pid.ToString(); TimeText = time;
        double? Average(int metric) => HistoryProcesses.Value(record, metrics, metric);
        double? Peak(int metric) => HistoryProcesses.Value(record, metrics, metric, true);
        string Text(int metric, double scale, string unit, int decimals) => Average(metric) is not { } average ? "—"
            : point ? Display.Number(average / scale, unit, decimals)
            : Display.Number(average / scale, "", decimals) + " / " + Display.Number((Peak(metric) ?? average) / scale, unit, decimals);
        CpuText = Text(HistoryDisk.Cpu, 1, " %", 1); MemoryText = Text(HistoryDisk.WorkingSet, 1048576, " MiB", point ? 1 : 0);
        NetworkText = point ? Average(HistoryDisk.Network) is { } network ? ProcessNetworkRate.Text(network) : "—" : Text(HistoryDisk.Network, 125000, " Mb/s", 2);
        // As in the history from memory, a sum of read and write needs both: a missing one must not pass for zero.
        IoText = Average(HistoryDisk.Read) is not { } read || Average(HistoryDisk.Write) is not { } write ? Loc.T("I/O nedostupné")
            : point ? Display.Number((read + write) / 1048576d, " MiB/s", 2)
            : Display.Number((read + write) / 1048576d, "", 2) + " / ≥ "
                + Display.Number(Math.Max(Peak(HistoryDisk.Read) ?? read, Peak(HistoryDisk.Write) ?? write) / 1048576d, " MiB/s", 2);
    }

    internal ProcessHistoryRow(ProcessHistorySample sample)
    {
        Sample = sample; NameText = sample.Name; PidText = sample.Key.Pid.ToString();
        CpuText = Display.Metric(sample.Cpu, " %"); MemoryText = sample.MemoryState == SampleState.Valid ? Display.Number(sample.WorkingBytes / 1048576d, " MiB", 1) : ProcessHistoryText.State(sample.MemoryState);
        IoText = ProcessHistoryRanking.Score(sample, ProcessHistoryMetric.Io) is var io && double.IsFinite(io)
            ? Display.Number(io / 1048576d, " MiB/s", 2) : Loc.T("I/O nedostupné");
        NetworkText = sample.Network is { } network ? (sample.NetworkPartial ? "≥ " : "") + ProcessNetworkRate.Text(network.PerSecond) : "—";
        TimeText = ProcessHistoryText.Time(sample.TimeNs, sample.WallTimeUnixNs);
    }
    internal ProcessHistoryRow(ProcessHistorySummary summary, int frames)
    {
        Sample = summary.Last; Summary = summary; NameText = summary.Last.Name; PidText = summary.Last.Key.Pid.ToString();
        string Pair(ProcessHistoryMetric metric, double scale, string unit, int decimals) => double.IsNaN(summary.Peak(metric)) ? "–"
            : Display.Number(summary.Average(metric) / scale, "", decimals) + " / " + Display.Number(summary.Peak(metric) / scale, unit, decimals);
        CpuText = Pair(ProcessHistoryMetric.Cpu, 1, " %", 1); MemoryText = Pair(ProcessHistoryMetric.Memory, 1048576, " MiB", 0);
        IoText = Pair(ProcessHistoryMetric.Io, 1048576, " MiB/s", 2); NetworkText = Pair(ProcessHistoryMetric.Network, 125000, " Mb/s", 2); TimeText = summary.Samples + " / " + frames;
    }
    public string NameText { get; }
    public string PidText { get; }
    public override string ToString() => NameText + ", PID " + PidText + ", " + TimeText;
    public string CpuText { get; }
    public string MemoryText { get; }
    public string IoText { get; }
    public string NetworkText { get; }
    public string TimeText { get; }
}

[WinRT.GeneratedWinRTExposedType]
public sealed partial class ProcessHistoryRows : ObservableCollection<ProcessHistoryRow>
{
    internal void Replace(IEnumerable<ProcessHistoryRow> rows)
    {
        Items.Clear(); foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count))); OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
