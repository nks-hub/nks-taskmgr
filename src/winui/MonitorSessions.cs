using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>One logged-on or process-bearing session with totals over its processes from the same frame.</summary>
internal sealed record UserSession(uint Id, SessionConnectState State, SessionProtocol Protocol, SampleState InfoState,
    string User, string Domain, string Station, string Client, int Members, ProcessBranchMetric Cpu, ProcessBranchBytes Working,
    ProcessBranchBytes Private, ProcessBranchMetric Io)
{
    internal static ProcessBranchMetric Metric(SessionSum sum) => new(sum.Value, (int)sum.Known, sum.Overflow != 0);
    internal static ProcessBranchBytes Bytes(SessionSum sum) => new(sum.Overflow != 0 ? 0 : (ulong)sum.Value, (int)sum.Known, sum.Overflow != 0);
}

public sealed partial class MonitorModel
{
    private bool sessionViewVisible;
    private long sessionsQueriedAt;
    internal IReadOnlyList<UserSession> Sessions { get; private set; } = [];
    internal Dictionary<ProcessKey, uint> ProcessSessions { get; } = [];
    internal SampleState SessionState { get; private set; } = SampleState.First;
    /// <summary>True while WM_WTSSESSION_CHANGE invalidates the native session cache; otherwise it is refreshed every 5 s.</summary>
    internal bool SessionNotifications { get; set; }

    /// <summary>Session data is aggregated per frame only while the view is shown; WTS itself is queried on change.</summary>
    internal void SetSessionViewVisible(bool value)
    {
        if (value && !sessionViewVisible) NativeFrame.InvalidateSessions();
        sessionViewVisible = value;
    }

    /// <summary>True while per-process network rates exist, from the ETW capture, the system snapshot or else from the energy counters.</summary>
    internal bool NetworkAvailable { get; private set; }
    /// <summary>Where the network and the read and write values of the rows came from in the last process frame.</summary>
    internal ProcessNetworkSource NetworkSource { get; private set; } = ProcessNetworkSource.Handles;
    internal ProcessDiskSource DiskSource { get; private set; } = ProcessDiskSource.IoCounters;
    /// <summary>Raised after a process frame that changed <see cref="NetworkSource"/> or <see cref="DiskSource"/>.</summary>
    internal event Action? SourcesChanged;

    /// <summary>Copies per-generation network rates to the rows; true when the network sort order may have changed.</summary>
    private bool ApplyProcessNetwork()
    {
        var rates = ProcessNetwork.Rates(out bool partial, out bool totalPartial);
        var source = ProcessNetwork.Choose(rates is not null, processExtensions);
        bool energy = source == ProcessNetworkSource.Handles;
        // Only the last source in the order opens a handle per process.
        if (energy) rates = ProcessEnergyNetwork.Rates(processes.Values.Where(row => !row.Ended && !row.Stale).Select(row => row.Key));
        else ProcessEnergyNetwork.Clear();
        // The lower-bound marks belong to the capture; the counters Windows lists itself are complete.
        if (source == ProcessNetworkSource.Snapshot) partial = totalPartial = false;
        NetworkAvailable = true;
        bool changed = false;
        foreach (var row in processes.Values) {
            ProcessNetworkRate? rate;
            if (source == ProcessNetworkSource.Snapshot) rate = row.Ended || row.Stale ? null : ProcessNetwork.SnapshotRate(row.Extension);
            else {
                var key = energy ? row.Key : CaptureKey(row);
                // ETW lists only processes with traffic; an energy counter that could not be read stays unknown.
                rate = key.Kind != GenerationKind.CreationTime && (!energy || key.Kind != GenerationKind.SequenceNumber) ? null
                    : rates!.TryGetValue(key, out var known) ? known : energy ? null : default(ProcessNetworkRate);
            }
            changed |= row.SetNetwork(rate, partial, totalPartial, ProcessVisualUpdates);
        }
        var disk = processExtensions ? ProcessDiskSource.Snapshot : ProcessDiskSource.IoCounters;
        if (NetworkSource != source || DiskSource != disk) { NetworkSource = source; DiskSource = disk; SourcesChanged?.Invoke(); }
        return changed && sortColumn == 7 && Mode != ProcessMode.Applications;
    }

    /// <summary>The GPU reading the rows show, so application totals use the same measurement as their processes.</summary>
    internal ProcessGpu.Reading? GpuReading { get; private set; }

    /// <summary>Copies the newest per-PID GPU use to the rows; true when the GPU sort order may have changed.</summary>
    private bool ApplyProcessGpu()
    {
        // A frame that lands after Pause keeps the last reading instead of the one cleared when the timer stopped.
        if (!Paused) GpuReading = ProcessGpu.Latest;
        var values = GpuReading?.ByProcess; bool changed = false;
        foreach (var row in processes.Values) {
            // A process without a GPU engine instance uses no GPU; a stale row hides its value through GpuText.
            var metric = values is null || row.Ended ? new Metric { State = SampleState.Unavailable }
                : new Metric { Value = values.GetValueOrDefault(row.Key.Pid), State = SampleState.Valid, Source = MetricSource.PerformanceCounter };
            changed |= row.SetGpu(metric, ProcessVisualUpdates);
        }
        bool details = ApplyProcessGpuDetails();
        return (changed && sortColumn == 10 || details && sortColumn is >= ProcessColumns.FirstMeasured and <= 34) && Mode != ProcessMode.Applications;
    }

    private bool gpuDetailColumns, energyColumns, gpuDetailsApplied, energyApplied;
    private ProcessGpu.Reading? labelledReading;
    private readonly Dictionary<(string Adapter, string Type), string> engineLabels = [];

    /// <summary>Whether the process table shows the GPU engine or GPU memory columns and the energy columns; hidden ones are not computed.</summary>
    internal void SetMeasuredColumns(bool gpuDetails, bool energy) { gpuDetailColumns = gpuDetails; energyColumns = energy; }

    /// <summary>Copies the busiest engine and the GPU memory of each process to the rows; true when a value changed.</summary>
    private bool ApplyProcessGpuDetails()
    {
        // One more pass after the columns are hidden clears the rows.
        if (!gpuDetailColumns && !gpuDetailsApplied) return false;
        gpuDetailsApplied = gpuDetailColumns;
        var reading = gpuDetailColumns ? GpuReading : null;
        if (!ReferenceEquals(reading, labelledReading)) { labelledReading = reading; engineLabels.Clear(); }
        bool changed = false;
        foreach (var row in processes.Values) {
            if (reading is null || row.Ended) { changed |= row.SetGpuDetails(null, -1, -1, ProcessVisualUpdates); continue; }
            string engine = "";
            if (reading.BusiestEngine.TryGetValue(row.Key.Pid, out var busiest) && !engineLabels.TryGetValue(busiest, out engine!))
                // The adapter of an engine is the resource id of its GPU in Výkon, so both show the same number.
                engineLabels[busiest] = engine = ProcessGpu.EngineLabel(resources.TryGetValue(busiest.Adapter, out var adapter) ? adapter.Title : null, busiest.Type);
            changed |= row.SetGpuDetails(engine, reading.Dedicated?.GetValueOrDefault(row.Key.Pid) ?? -1, reading.Shared?.GetValueOrDefault(row.Key.Pid) ?? -1, ProcessVisualUpdates);
        }
        return changed;
    }

    /// <summary>Scores the energy use of each process from the values its row holds; true when the energy sort order may have changed.</summary>
    private bool ApplyProcessEnergy()
    {
        if (!energyColumns) {
            if (energyApplied) foreach (var row in processes.Values) row.ClearEnergy(ProcessVisualUpdates);
            energyApplied = false;
            return false;
        }
        energyApplied = true;
        // Without GPU counters in Windows no process uses a GPU engine; while a reading is only pending the level stays unknown.
        bool noGpu = GpuReading is null && ProcessGpu.Unavailable, changed = false;
        foreach (var row in processes.Values) {
            // The idle process reports the time nothing ran.
            bool known = row.Key.Pid != 0 && !row.Ended && !row.Stale && row.Cpu.State == SampleState.Valid && row.ReadIo.State == SampleState.Valid
                && row.WriteIo.State == SampleState.Valid && (noGpu || row.Gpu.State == SampleState.Valid);
            changed |= row.SetEnergy(!known ? ProcessEnergy.Unknown : ProcessEnergy.Score(row.Cpu.Value, LogicalProcessors, row.ReadIo.Value + row.WriteIo.Value,
                noGpu ? 0 : row.Gpu.Value), ProcessTime, ProcessVisualUpdates);
        }
        return changed && sortColumn is 35 or 36 && Mode != ProcessMode.Applications;
    }

    /// <summary>Copies the background-read column values to the rows; true when their sort order may have changed.</summary>
    private bool ApplyProcessQueries()
    {
        // Queries follow the visible process table; a hidden one keeps its rows until it is shown again.
        if (!ProcessQueries.Enabled && !describeNames && !SearchReadsFacts || !ProcessVisualUpdates) return false;
        bool ordered = NamesOrder;
        ProcessQueries.Request(processes.Keys, describeNames || SearchReadsFacts, ordered);
        bool changed = false, named = false;
        foreach (var row in processes.Values) {
            var facts = ProcessQueries.FactsOf(row.Key);
            named |= !ReferenceEquals(row.Queried, facts);
            changed |= row.SetQueried(facts, ProcessQueries.GuiOf(row.Key), true);
        }
        return (changed && sortColumn >= ProcessColumns.FirstQueried || named && ordered) && (Mode != ProcessMode.Applications || SearchReadsFacts);
    }

    /// <summary>
    /// Reads the descriptions of every process while the process table is hidden, for a view that shows the Name cell outside of it
    /// (Spojení a porty). The rows are not notified: a hidden table refreshes every row when it is shown again.
    /// </summary>
    internal void DescribeHiddenProcesses()
    {
        if (!describeNames || ProcessVisualUpdates) return;
        ProcessQueries.Request(processes.Keys, true, true);
        foreach (var row in processes.Values) row.SetQueried(ProcessQueries.FactsOf(row.Key), ProcessQueries.GuiOf(row.Key), false);
    }

    private bool describeNames;
    /// <summary>True when the Name cells lead with the file description, so the search and the name sort read it too; Aplikace keeps file names.</summary>
    private bool NamesDescribed => describeNames && Mode != ProcessMode.Applications;
    /// <summary>True while the row order or the filter depends on facts read per process (descriptions, paths), so they are read for every process and not only for rows on screen.</summary>
    private bool NamesOrder => NamesDescribed && sortColumn == 0 || SearchReadsFacts;
    /// <summary>True while a search text is there or system processes are hidden; the facts they depend on are then read for every process.</summary>
    internal bool SearchReadsFacts => query.Length > 0 || hideSystem;

    /// <summary>Follows <see cref="ProcessNames.Mode"/>; only the model behind the main process table is told, fixtures keep file names.</summary>
    internal void SetNameDescriptions(bool value)
    {
        if (describeNames == value) return;
        describeNames = value; held = false;
        // A hidden table refreshes every row when it is shown again.
        if (ProcessVisualUpdates) foreach (var row in processes.Values) row.NotifyNameTexts();
        Rebuild(true);
    }

    /// <summary>Between process frames: shows the names read for rows that came into view; true when that reordered or refiltered the rows.</summary>
    internal bool RefreshProcessNames()
    {
        if (!describeNames && !SearchReadsFacts || !ProcessQueries.NamesDue || !ProcessVisualUpdates) return false;
        if (!ApplyProcessQueries() || held) return false;
        Rebuild();
        return true;
    }

    /// <summary>ETW samples carry the creation time even where rows are keyed by sequence number.</summary>
    private static ProcessKey CaptureKey(ProcessRow row) => row.Key.Kind == GenerationKind.SequenceNumber && row.Created100ns != 0
        ? row.Key with { Kind = GenerationKind.CreationTime, Generation = row.Created100ns } : row.Key;

    /// <summary>Top processes by bytes read and written on one physical disk, from the ETW capture; null when it has no complete window.</summary>
    public List<(ProcessRow Row, double BytesPerSecond)>? TopDiskConsumers(uint disk)
    {
        if (ProcessNetwork.DiskRates(disk) is not { } rates) return null;
        var result = new List<(ProcessRow Row, double BytesPerSecond)>();
        foreach (var row in processes.Values)
            if (row.Key.Pid != 0 && !row.Ended && !row.Stale && rates.TryGetValue(CaptureKey(row), out var rate) && rate.Read + rate.Write > 0)
                result.Add((row, rate.Read + rate.Write));
        result.Sort((a, b) => b.BytesPerSecond.CompareTo(a.BytesPerSecond));
        if (result.Count > 3) result.RemoveRange(3, result.Count - 3);
        return result;
    }

    private void ReadSessions(NativeFrame frame, FrameView view)
    {
        if (!sessionViewVisible || (view.Flags & FrameFlags.ProcessData) == 0) return;
        long now = Environment.TickCount64;
        if (!SessionNotifications && now - sessionsQueriedAt >= 5000) { NativeFrame.InvalidateSessions(); sessionsQueriedAt = now; }
        frame.ReadSessions(data => ApplySessions(view, data));
    }

    private unsafe void ApplySessions(FrameView view, SessionData data)
    {
        SessionState = data.State;
        ProcessSessions.Clear();
        uint count = Math.Min(data.ProcessCount, view.Processes.ProcessCount);
        for (uint i = 0; i < count; ++i) {
            var source = view.Processes.Processes[i];
            ProcessSessions[new ProcessKey(BootIdentity.Identifier, source.Pid, source.GenerationKind, source.Generation)] = data.ProcessSessions[i];
        }
        var sessions = new List<UserSession>((int)data.SessionCount);
        for (uint i = 0; i < data.SessionCount; ++i) {
            var item = data.Sessions[i];
            // The native list already omits sessions WTS reports without a user; this also drops unreadable empty ones.
            if (item.ProcessCount == 0 && item.User.Length == 0) continue;
            sessions.Add(new(item.SessionId, item.State, item.Protocol, item.InfoState, item.User.Copy(), item.Domain.Copy(), item.Station.Copy(),
                item.Client.Copy(), (int)item.ProcessCount, UserSession.Metric(item.CpuPercent), UserSession.Bytes(item.WorkingSetBytes),
                UserSession.Bytes(item.PrivateBytes), UserSession.Metric(item.IoBytesPerSecond)));
        }
        Sessions = sessions;
    }
}
