using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What the store answered for one moment or stretch: the processes, ranked by one quantity for a stretch, and the gaps that explain an empty answer.</summary>
/// <param name="Rows">The processes from the memory of the application, when that answered; the store was not asked then.</param>
/// <param name="Fallback">True when memory answers because the store had nothing for the stretch.</param>
/// <param name="MemoryFrames">How many snapshots memory holds of the stretch.</param>
internal sealed record HistoryProcessAnswer(HistoryScope Scope, int Rank, HistoryProcessResult? Result, HistoryGap[] Gaps, bool Failed, HistoryMemoryRow[]? Rows = null, bool Fallback = false, int MemoryFrames = 0);

/// <summary>
/// Reads the processes of the scope the page asks for, one read at a time on the history worker. A scope asked for while a read
/// is running is read when that one ends, so the newest request wins; the answer before stays until the next one is in. A
/// scope that follows the clock is read again every half minute.
/// </summary>
internal sealed class HistoryProcessReader
{
    internal const int RankCpu = 0, RankMemory = 1, RankDisk = 2, RankNetwork = 3;
    private const long RefreshMs = 30_000;
    private HistoryScope desired;
    private int desiredRank;
    private long toleranceMs;
    private bool wanted, live;
    private Task<HistoryProcessAnswer>? pending;
    private long answeredAtMs;

    internal HistoryProcessAnswer? Answer { get; private set; }
    /// <summary>True while an answer for the scope that was asked for last is not in.</summary>
    internal bool Reading => wanted && (pending is not null || Answer is null || !Matches(Answer));

    /// <summary>The metrics of the store that rank the processes for a quantity of the table.</summary>
    internal static int[] Metrics(int rank) => rank switch {
        RankMemory => [HistoryDisk.WorkingSet], RankDisk => [HistoryDisk.Read, HistoryDisk.Write], RankNetwork => [HistoryDisk.Network], _ => [HistoryDisk.Cpu]
    };

    /// <summary>
    /// Whether two scopes ask the same. A moment or a stretch the user chose is asked exactly; the window that follows the
    /// clock moves every second, so a drift of a fiftieth of it, and not less than ten seconds, is the same stretch.
    /// </summary>
    internal static bool Near(HistoryScope read, HistoryScope asked, bool following)
    {
        if (read.Mode != asked.Mode) return false;
        if (!following || asked.Selected) return read.StartMs == asked.StartMs && read.EndMs == asked.EndMs;
        long tolerance = asked.Moment ? 2500 : Math.Max(10_000, (asked.EndMs - asked.StartMs) / 50);
        return Math.Abs(read.StartMs - asked.StartMs) <= tolerance && Math.Abs(read.EndMs - asked.EndMs) <= tolerance;
    }

    /// <summary>Sets what the page wants to show. <paramref name="frameToleranceMs"/> is how far before a moment the frame may lie; <paramref name="following"/> says that the scope is the window that follows the clock.</summary>
    internal void Want(HistoryScope scope, long frameToleranceMs, int rank, bool following)
    {
        desired = scope; desiredRank = rank; toleranceMs = frameToleranceMs; live = following; wanted = true;
    }

    internal void Stop() => wanted = false;

    /// <summary>Forgets the answer, after the stored history was deleted.</summary>
    internal void Reset() { Answer = null; }

    private bool Matches(HistoryProcessAnswer answer) => (answer.Scope.Moment || answer.Rank == desiredRank) && Near(answer.Scope, desired, live);

    /// <summary>Takes in a finished read and starts the next one when the answer does not match what is wanted. True when the answer changed.</summary>
    internal bool Pump(HistoryDisk? disk, long nowMs)
    {
        bool changed = false;
        if (pending is { IsCompleted: true } done) {
            var asked = pendingFor;
            pending = null;
            if (done.IsFaulted) {
                _ = done.Exception;
                Answer = new(asked.Scope, asked.Rank, null, [], true); answeredAtMs = nowMs; changed = true;
            } else if (!done.IsCanceled) { Answer = done.Result; answeredAtMs = nowMs; changed = true; }
        }
        if (!wanted || pending is not null || disk is null || !disk.State.Readable) return changed;
        if (Answer is { } answer && Matches(answer) && !((live || answer.Failed) && nowMs - answeredAtMs >= RefreshMs)) return changed;
        var scope = desired; int rank = desiredRank; long tolerance = toleranceMs;
        pendingFor = (scope, rank);
        pending = disk.Run(store => {
            if (scope.Moment) {
                var frame = store.QueryProcessesAt(scope.StartMs, tolerance);
                var gaps = frame is null ? store.ReadGaps(Math.Max(0, scope.StartMs - tolerance), scope.StartMs + 1, 0, 8, out _) : [];
                return new HistoryProcessAnswer(scope, rank, frame, gaps, false);
            }
            var holes = store.ReadGaps(scope.StartMs, scope.EndMs, 2 * NativeHistoryStore.FrameMilliseconds, 32, out _);
            return new HistoryProcessAnswer(scope, rank, HistoryProcesses.Rank(store, scope.StartMs, scope.EndMs, Metrics(rank)), holes, false);
        });
        return changed;
    }

    private (HistoryScope Scope, int Rank) pendingFor;
}

/// <summary>What a process did, in the units of the cells (percent, bytes, bytes per second); null where it was not measured.</summary>
internal readonly record struct HistoryProcessValues(double? Cpu, double? CpuPeak, double? Memory, double? MemoryPeak, double? Disk, double? DiskPeak, double? Network, double? NetworkPeak, bool DiskPeakLowerBound = false);

/// <summary>A process of the memory of the application, as the table of processes takes it in.</summary>
internal sealed record HistoryMemoryRow(ProcessKey Key, string Name, HistoryProcessValues Values, int Samples);

/// <summary>One row of the table of processes: a process of the history and what it did, written for its cells.</summary>
public sealed partial class HistoryProcessLine
{
    private const string Missing = "—";

    /// <param name="physicalBytes">Installed memory, for the tint of the memory cell; 0 when it is not known.</param>
    internal HistoryProcessLine(HistoryProcessRecord record, ushort[] metrics, bool point, ulong physicalBytes, bool heatMap)
        : this(new ProcessKey(record.Identity.Boot, record.Identity.Pid, record.Identity.Kind, record.Identity.Generation), record.Name, record.Identity.Pid, StoredValues(record, metrics),
            point, physicalBytes, heatMap, Loc.T("Průměr za snímek"), HistoryRange.Duration((long)Math.Min(record.PresenceMs, long.MaxValue)), (int)record.Samples)
    {
        // What the cells sum up or leave out: private memory beside the working set, reading and writing apart.
        string Part(string name, int metric, string unit, int decimals) => HistoryProcesses.Value(record, metrics, metric) is { } value ? "\n" + name + ": " + Display.Number(value / 1048576, unit, decimals) : "";
        MemoryTip += Part(Loc.T("Soukromá paměť"), HistoryDisk.PrivateBytes, " MiB", 0);
        DiskTip += Part(Loc.T("Čtení I/O"), HistoryDisk.Read, " MiB/s", 2) + Part(Loc.T("Zápis I/O"), HistoryDisk.Write, " MiB/s", 2);
    }

    /// <summary>A process of the memory of the application: for a moment one sample, for a stretch its averages and highest samples.</summary>
    internal HistoryProcessLine(HistoryMemoryRow row, bool point, ulong physicalBytes, bool heatMap)
        : this(row.Key, row.Name, row.Key.Pid, row.Values, point, physicalBytes, heatMap, Loc.T("Hodnota jednoho vzorku z paměti"), null, row.Samples) { }

    private HistoryProcessLine(ProcessKey key, string name, uint pid, HistoryProcessValues values, bool point, ulong physicalBytes, bool heatMap, string pointTip, string? presence, int samples)
    {
        Key = key;
        NameText = name.Length > 0 ? name : "PID " + pid; PidText = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string Tip(string? peak, bool measured) => !measured ? Loc.T("Nezaznamenáno") : point ? pointTip
            : Loc.F("Průměr za dobu, kdy byl proces zaznamenán. Nejvyšší vzorek: {0}", peak ?? Missing);
        CpuValue = values.Cpu ?? double.NaN;
        CpuText = double.IsNaN(CpuValue) ? Missing : Display.Number(CpuValue, " %", 1);
        CpuTip = Tip(values.CpuPeak is { } cpuPeak ? Display.Number(cpuPeak, " %", 1) : null, !double.IsNaN(CpuValue));
        MemoryValue = values.Memory ?? double.NaN;
        MemoryText = double.IsNaN(MemoryValue) ? Missing : Display.Number(MemoryValue / 1048576, " MiB", 0);
        MemoryTip = Tip(values.MemoryPeak is { } memoryPeak ? Display.Number(memoryPeak / 1048576, " MiB", 0) : null, !double.IsNaN(MemoryValue));
        DiskValue = values.Disk ?? double.NaN;
        DiskText = double.IsNaN(DiskValue) ? Missing : Display.Number(DiskValue / 1048576, " MiB/s", 2);
        DiskTip = Tip(values.DiskPeak is { } diskPeak ? (values.DiskPeakLowerBound ? "≥ " : "") + Display.Number(diskPeak / 1048576, " MiB/s", 2) : null, !double.IsNaN(DiskValue));
        NetworkValue = values.Network ?? double.NaN;
        NetworkText = double.IsNaN(NetworkValue) ? Missing : Display.Number(NetworkValue / 125000, " Mb/s", 2);
        NetworkTip = Tip(values.NetworkPeak is { } networkPeak ? Display.Number(networkPeak / 125000, " Mb/s", 2) : null, !double.IsNaN(NetworkValue));

        CpuStep = Step(CpuValue, ProcessHeat.Percent); MemoryStep = physicalBytes > 0 ? Step(MemoryValue / (physicalBytes / 100d), ProcessHeat.Percent) : 0;
        DiskStep = Step(DiskValue / 1048576, ProcessHeat.Rate); NetworkStep = Step(NetworkValue / 125000, ProcessHeat.Rate);
        CpuHeat = heatMap ? ThemePalette.Heat(CpuStep) : null; MemoryHeat = heatMap ? ThemePalette.Heat(MemoryStep) : null;
        DiskHeat = heatMap ? ThemePalette.Heat(DiskStep) : null; NetworkHeat = heatMap ? ThemePalette.Heat(NetworkStep) : null;
        CpuInk = Ink(CpuText); MemoryInk = Ink(MemoryText); DiskInk = Ink(DiskText); NetworkInk = Ink(NetworkText);
        Tooltip = name + "\n" + Loc.F("Původní PID: {0}", pid)
            + (presence is null ? "" : "\n" + Loc.F("Přítomnost mezi zaznamenanými: {0} · vzorků {1}", presence, samples));
    }

    /// <summary>The averages and the highest samples of a stored process; read and write are stored apart, so the highest disk rate is a lower bound.</summary>
    private static HistoryProcessValues StoredValues(HistoryProcessRecord record, ushort[] metrics)
    {
        double? Average(int metric) => HistoryProcesses.Value(record, metrics, metric);
        double? Peak(int metric) => HistoryProcesses.Value(record, metrics, metric, true);
        // As in the Processes table, a sum of read and write needs both: a missing one must not pass for zero.
        double? disk = Average(HistoryDisk.Read) is { } read && Average(HistoryDisk.Write) is { } write ? read + write : null;
        double? diskPeak = Peak(HistoryDisk.Read) is { } readPeak && Peak(HistoryDisk.Write) is { } writePeak ? Math.Max(readPeak, writePeak) : null;
        return new(Average(HistoryDisk.Cpu), Peak(HistoryDisk.Cpu), Average(HistoryDisk.WorkingSet), Peak(HistoryDisk.WorkingSet), disk, diskPeak,
            Average(HistoryDisk.Network), Peak(HistoryDisk.Network), true);
    }

    private static int Step(double value, double[] thresholds) => double.IsNaN(value) ? 0 : ProcessHeat.Step(value, thresholds);
    private static SolidColorBrush Ink(string text) => Display.Brush(text == Missing || QuietValue.Is(text) ? 0x95a4adu : 0xe9eef0u);

    /// <summary>The identity of the process, which is also what its icon and a running process are looked up by.</summary>
    public ProcessKey Key { get; }
    /// <summary>What the icon is looked up by: the process itself, or one of the same name that runs when this one has ended.</summary>
    public ProcessKey? IconKey => Stand ?? Key;
    internal ProcessKey? Stand { get; set; }
    public string NameText { get; }
    public string PidText { get; }
    public string Tooltip { get; }
    public string CpuText { get; }
    public string MemoryText { get; }
    public string DiskText { get; }
    public string NetworkText { get; }
    public string CpuTip { get; }
    public string MemoryTip { get; }
    public string DiskTip { get; }
    public string NetworkTip { get; }
    public SolidColorBrush? CpuHeat { get; }
    public SolidColorBrush? MemoryHeat { get; }
    public SolidColorBrush? DiskHeat { get; }
    public SolidColorBrush? NetworkHeat { get; }
    public SolidColorBrush CpuInk { get; }
    public SolidColorBrush MemoryInk { get; }
    public SolidColorBrush DiskInk { get; }
    public SolidColorBrush NetworkInk { get; }
    /// <summary>The averages that the cells show, not a number where the store did not measure it.</summary>
    internal double CpuValue { get; }
    internal double MemoryValue { get; }
    internal double DiskValue { get; }
    internal double NetworkValue { get; }
    internal int CpuStep { get; }
    internal int MemoryStep { get; }
    internal int DiskStep { get; }
    internal int NetworkStep { get; }
    public override string ToString() => NameText + ", PID " + PidText + ", CPU " + CpuText + ", " + MemoryText + ", " + DiskText + ", " + NetworkText;
}

/// <summary>Builds and orders the rows of the table, and words what stands above it.</summary>
internal static class HistoryProcessLines
{
    internal const int ColumnName = 0, ColumnCpu = 1, ColumnMemory = 2, ColumnDisk = 3, ColumnNetwork = 4;

    internal static HistoryProcessLine[] Build(HistoryProcessResult result, bool point, ulong physicalBytes, bool heatMap)
    {
        var lines = new HistoryProcessLine[result.Processes.Length];
        for (int i = 0; i < lines.Length; ++i) lines[i] = new(result.Processes[i], result.Metrics, point, physicalBytes, heatMap);
        return lines;
    }

    internal static HistoryProcessLine[] Build(HistoryMemoryRow[] rows, bool point, ulong physicalBytes, bool heatMap)
    {
        var lines = new HistoryProcessLine[rows.Length];
        for (int i = 0; i < lines.Length; ++i) lines[i] = new(rows[i], point, physicalBytes, heatMap);
        return lines;
    }

    /// <summary>The quantity that ranks a stretch for the column the table is ordered by.</summary>
    internal static int RankFor(int column) => column switch {
        ColumnMemory => HistoryProcessReader.RankMemory, ColumnDisk => HistoryProcessReader.RankDisk, ColumnNetwork => HistoryProcessReader.RankNetwork, _ => HistoryProcessReader.RankCpu
    };

    /// <summary>Orders the rows by a column. A row without a value goes last whichever way the column runs, and equal values are told apart by name.</summary>
    internal static HistoryProcessLine[] Sort(IEnumerable<HistoryProcessLine> lines, int column, bool descending)
    {
        double Value(HistoryProcessLine line) => column switch {
            ColumnCpu => line.CpuValue, ColumnMemory => line.MemoryValue, ColumnDisk => line.DiskValue, ColumnNetwork => line.NetworkValue, _ => 0
        };
        int sign = descending ? -1 : 1;
        var result = lines.ToArray();
        Array.Sort(result, (a, b) => {
            int order;
            if (column == ColumnName) order = sign * string.Compare(a.NameText, b.NameText, StringComparison.CurrentCultureIgnoreCase);
            else {
                double x = Value(a), y = Value(b);
                order = double.IsNaN(x) ? double.IsNaN(y) ? 0 : 1 : double.IsNaN(y) ? -1 : sign * x.CompareTo(y);
            }
            return order != 0 ? order : string.Compare(a.NameText, b.NameText, StringComparison.CurrentCultureIgnoreCase);
        });
        return result;
    }

    /// <summary>The title of the table: the time of a moment, or the two ends of a stretch.</summary>
    internal static string Title(HistoryScope scope, long nowMs) => Loc.F("Procesy {0}", RangeText(scope, nowMs));

    /// <summary>The title over the list of starts and ends: the stretch they are listed for.</summary>
    internal static string EventsTitle(HistoryScope scope, long nowMs) => Loc.F("Spuštěné a ukončené {0}", RangeText(scope, nowMs));

    private static string RangeText(HistoryScope scope, long nowMs) => scope.Moment ? HistoryRange.Moment(scope.StartMs, nowMs, true)
        : HistoryRange.Moment(scope.StartMs, nowMs, false) + " – " + HistoryRange.Moment(scope.EndMs, nowMs, false);

    /// <summary>
    /// The line under the table: where the rows come from, and why there are none. A store keeps only the most active processes
    /// of each frame, which is said once; a read that failed is told apart from a time that was not recorded.
    /// </summary>
    internal static string Source(HistoryProcessAnswer? answer, bool reading)
    {
        if (answer is null) return reading ? Loc.T("Čtu historii z disku…") : "";
        if (answer.Failed) return Loc.T("Historii z disku se nepodařilo přečíst.");
        if (answer.Rows is not null)
            return answer.MemoryFrames == 0 ? answer.Scope.Moment ? Loc.T("Žádný zachycený snímek") : Loc.T("V úseku nic není zaznamenáno")
                : answer.Fallback ? Loc.T("V historii na disku pro tento úsek nic není. Zobrazená je část, kterou ještě drží paměť.") : Loc.T("Zdroj: paměť aplikace, jen posledních několik minut");
        string source = Loc.T("Zdroj: historie na disku, uložené jsou jen nejvytíženější procesy");
        if (answer.Result is { } result) return result.Truncated ? source + ". " + Loc.T("V úseku je víc procesů, než jeden dotaz pojme; pořadí není úplné.") : source;
        string reason = answer.Gaps.Length > 0 ? HistoryGaps.Reason(answer.Gaps[^1].Reason) : Loc.T("Bez záznamu");
        return answer.Scope.Moment ? Loc.T("Žádný zachycený snímek") + "  ·  " + reason : Loc.T("V úseku nic není zaznamenáno") + "  ·  " + reason;
    }

    /// <summary>
    /// A moment or a stretch with no process list in the store, a process that was recorded for a part of a stretch only, and a
    /// store that holds nothing, with values invented for the purpose.
    /// </summary>
    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var boot = new BootIdentifier(1, 2);
        ushort[] metrics = [.. HistoryDisk.ProcessMetrics];
        static HistoryProcessRecord Record(BootIdentifier boot, uint pid, string name, uint mask, double[] average, double[] maximum, ulong presence = 60_000) =>
            new(new HistoryProcessIdentity(boot, pid, GenerationKind.CreationTime, pid + 7), name, presence, 12, mask, average, maximum);
        double[] Values(double cpu, double memory, double read, double write, double network) => [cpu, memory, memory / 2, read, write, network];
        var busy = new HistoryProcessLine(Record(boot, 10, "busy.exe", 0b111111, Values(42.5, 300 << 20, 2 << 20, 1 << 20, 250_000), Values(90, 320 << 20, 8 << 20, 4 << 20, 1_250_000)), metrics, false, 8UL << 30, true);
        Require(busy.CpuText == Display.Number(42.5, " %", 1) && busy.MemoryText == Display.Number(300, " MiB", 0) && busy.DiskText == Display.Number(3, " MiB/s", 2)
            && busy.NetworkText == Display.Number(2, " Mb/s", 2) && busy.CpuStep == 4 && busy.MemoryStep == 1 && busy.DiskStep == 2 && busy.NetworkStep == 2
            && busy.CpuTip.Contains(Display.Number(90, " %", 1), StringComparison.Ordinal) && busy.DiskTip.Contains("≥ " + Display.Number(8, " MiB/s", 2), StringComparison.Ordinal)
            && busy.NetworkTip.Contains(Display.Number(10, " Mb/s", 2), StringComparison.Ordinal) && busy.Key.Pid == 10 && busy.Key.Boot == boot && busy.IconKey == busy.Key,
            "The averages and the highest samples of a stretch were not worded for the cells.");

        // Only the memory was measured: the other cells are missing, never zero, and a sum of read and write needs both.
        var partial = new HistoryProcessLine(Record(boot, 11, "", 0b000010 | 0b001000, Values(0, 5 << 20, 4096, 0, 0), Values(0, 6 << 20, 4096, 0, 0)), metrics, false, 0, true);
        Require(partial.NameText == "PID 11" && partial.CpuText == "—" && partial.DiskText == "—" && partial.NetworkText == "—" && partial.MemoryText == Display.Number(5, " MiB", 0)
            && double.IsNaN(partial.CpuValue) && double.IsNaN(partial.DiskValue) && partial.CpuStep == 0 && partial.DiskStep == 0 && partial.MemoryStep == 0 && partial.CpuHeat is null
            && partial.CpuTip == Loc.T("Nezaznamenáno"), "A value that was not measured was written as a measured zero, or a sum was made of half of its parts.");
        var moment = new HistoryProcessLine(Record(boot, 12, "idle.exe", 0b111111, Values(0, 1 << 20, 0, 0, 0), Values(0, 1 << 20, 0, 0, 0)), metrics, true, 8UL << 30, false);
        Require(moment.CpuText == Display.Number(0, " %", 1) && moment.CpuTip == Loc.T("Průměr za snímek") && moment.CpuHeat is null && moment.DiskText == Display.Number(0, " MiB/s", 2), "A moment did not say its values are averages of a frame, or a zero was lost.");

        // Order: a row without a value is last whichever way the column runs; equal values are ordered by name.
        var rows = new[] { busy, partial, moment };
        Require(Sort(rows, ColumnCpu, true).Select(row => row.Key.Pid).SequenceEqual([10u, 12u, 11u]) && Sort(rows, ColumnCpu, false).Select(row => row.Key.Pid).SequenceEqual([12u, 10u, 11u])
            && Sort(rows, ColumnMemory, true).Select(row => row.Key.Pid).SequenceEqual([10u, 11u, 12u]) && Sort(rows, ColumnName, false)[0].Key.Pid == 10u
            && Sort(rows, ColumnNetwork, true)[^1].Key.Pid == 11u && Sort([], ColumnCpu, true).Length == 0, "The table was not ordered by its columns.");
        Require(RankFor(ColumnName) == HistoryProcessReader.RankCpu && RankFor(ColumnMemory) == HistoryProcessReader.RankMemory && RankFor(ColumnDisk) == HistoryProcessReader.RankDisk
            && HistoryProcessReader.Metrics(HistoryProcessReader.RankDisk).SequenceEqual([HistoryDisk.Read, HistoryDisk.Write]) && HistoryProcessReader.Metrics(99).SequenceEqual([HistoryDisk.Cpu]),
            "A column of the table does not rank by its quantity.");

        // Which scopes read the same answer.
        var window = new HistoryScope(HistoryScopeMode.Stretch, 1_000_000, 2_000_000, false);
        Require(HistoryProcessReader.Near(window, window with { StartMs = 1_005_000, EndMs = 2_005_000 }, true) && !HistoryProcessReader.Near(window, window with { StartMs = 1_005_000, EndMs = 2_005_000 }, false)
            && !HistoryProcessReader.Near(window, window with { EndMs = 2_100_000 }, true) && !HistoryProcessReader.Near(window, window with { Mode = HistoryScopeMode.Moment }, true)
            && !HistoryProcessReader.Near(window with { Selected = true }, window with { Selected = true, EndMs = 2_000_001 }, true)
            && HistoryProcessReader.Near(new(HistoryScopeMode.Moment, 5000, 5000, false), new(HistoryScopeMode.Moment, 6000, 6000, false), true)
            && !HistoryProcessReader.Near(new(HistoryScopeMode.Moment, 5000, 5000, false), new(HistoryScopeMode.Moment, 9000, 9000, false), true),
            "Scopes were read again for a drift of the clock, or not read again for a change the user made.");

        // What stands under the table.
        var scope = new HistoryScope(HistoryScopeMode.Moment, 1_900_000_000_000, 1_900_000_000_000, true);
        Require(Source(null, true) == Loc.T("Čtu historii z disku…") && Source(null, false).Length == 0
            && Source(new(scope, 0, null, [], true), false) == Loc.T("Historii z disku se nepodařilo přečíst.")
            && Source(new(scope, 0, null, [new() { Reason = HistoryGapReason.Sleep }], false), false).EndsWith(HistoryGaps.Reason(HistoryGapReason.Sleep), StringComparison.Ordinal)
            && Source(new(scope, 0, null, [], false), false).EndsWith(Loc.T("Bez záznamu"), StringComparison.Ordinal)
            && Source(new(window, 0, null, [], false), false).StartsWith(Loc.T("V úseku nic není zaznamenáno"), StringComparison.Ordinal)
            && Source(new(window, 0, new(0, 1, 3, false, metrics, []), [], false), false) == Loc.T("Zdroj: historie na disku, uložené jsou jen nejvytíženější procesy")
            && Source(new(window, 0, new(0, 1, 3, true, metrics, []), [], false), false).Contains(Loc.T("V úseku je víc procesů, než jeden dotaz pojme; pořadí není úplné."), StringComparison.Ordinal),
            "The line under the table did not say where the rows come from or why there are none.");
        Require(Title(scope, scope.StartMs) == Loc.F("Procesy {0}", HistoryRange.Moment(scope.StartMs, scope.StartMs, true)) && Title(window, 1_500_000).Contains(" – ", StringComparison.Ordinal),
            "The title of the table does not name the moment or the stretch.");
    }
}
