using System.Diagnostics;
using System.Globalization;
using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>
/// The data of this computer, read through the native library of the application. The monitor starts with the first tool
/// call that is allowed and is closed after <see cref="IdleMilliseconds"/> without a call, so a client that only holds the server
/// open costs nothing. It samples once a second, reads no disk health and no sensors, and the history store is opened for reading only.
/// </summary>
internal sealed class McpLiveData(string folder) : IMcpData
{
    internal const long IdleMilliseconds = 45_000;
    private const int FirstSampleWaitMs = 4500;
    private NativeMonitor? monitor;
    private NativeFrame? processFrame, resourceFrame;
    private int processFrames;
    private long lastUse;
    private NativeServices? services;
    private NativeServiceFrame? serviceFrame;
    private NativeHistoryStore? store;

    public void Dispose() => Release();

    public void Release()
    {
        processFrame?.Dispose(); resourceFrame?.Dispose(); serviceFrame?.Dispose();
        processFrame = resourceFrame = null; serviceFrame = null; processFrames = 0;
        monitor?.Dispose(); monitor = null;
        services?.Dispose(); services = null;
        store?.Dispose(); store = null;
    }

    public void ReleaseIfIdle(long idleMilliseconds)
    {
        if ((monitor is not null || services is not null || store is not null) && Environment.TickCount64 - lastUse >= idleMilliseconds) Release();
    }

    // ---- the monitor ----

    private void Start()
    {
        lastUse = Environment.TickCount64;
        if (monitor is not null) { Drain(); return; }
        var opened = NativeMonitor.Open(1000, paused: true);
        try {
            // Reading the health of disks sends requests to them; this server leaves that to the application.
            try { opened.SetDiskHealth(false, false); } catch (EntryPointNotFoundException) { }
            opened.SetPaused(false);
        } catch { opened.Dispose(); throw; }
        monitor = opened;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < FirstSampleWaitMs) {
            Drain();
            if (processFrames >= 2 && resourceFrame is not null) break;
            Thread.Sleep(50);
        }
    }

    /// <summary>Takes in what the monitor published since the last read; a frame that carries both kinds of data is kept for both.</summary>
    private void Drain()
    {
        if (monitor is null) return;
        for (;;) {
            var frame = monitor.Read();
            if (frame is null) return;
            FrameFlags flags = 0;
            frame.Read(view => flags = view.Flags);
            bool process = (flags & FrameFlags.ProcessData) != 0, resource = (flags & FrameFlags.ResourceData) != 0;
            if (process && resource) {
                processFrame?.Dispose(); resourceFrame?.Dispose();
                resourceFrame = frame.Clone(); processFrame = frame; ++processFrames;
            } else if (process) { processFrame?.Dispose(); processFrame = frame; ++processFrames; }
            else if (resource) { resourceFrame?.Dispose(); resourceFrame = frame; }
            else frame.Dispose();
        }
    }

    private static long AgeMs(long measuredNs) => measuredNs > 0 ? Math.Max(0, (NativeMonitor.MonotonicNowNs - measuredNs) / 1_000_000) : -1;

    private static unsafe string Copy(String16 text) => text.Length > 4096 ? text.Data is null ? "" : new string(text.Data, 0, 4096) : text.Copy();

    private static ProcessMeasurements? ReadProcessMeasurements(NativeFrame frame)
    {
        ProcessMeasurements? result = null;
        try { frame.ReadMeasurements(data => { if ((data.Flags & FrameFlags.ProcessData) != 0) result = data.Processes; }); }
        catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        return result;
    }

    public unsafe ProcessSet Processes()
    {
        Start();
        var frame = processFrame ?? throw new McpDataException("The first process sample is not available yet. Ask again in a few seconds.");
        ProcessSet? result = null;
        var measurements = ReadProcessMeasurements(frame);
        Metric power = new() { State = SampleState.Unavailable, Source = MetricSource.ProcessorTime };
        ushort[] efficiency = [];
        try {
            frame.ReadSensors(data => {
                power = data.CpuPowerWatts;
                if (data.ProcessorEfficiency is not null && data.ProcessorCount is > 0 and <= 4096) efficiency = new ReadOnlySpan<ushort>(data.ProcessorEfficiency, (int)data.ProcessorCount).ToArray();
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        var extras = new Dictionary<uint, (ProcessExtraInfo Extra, ProcessExtensionInfo? Extension)>();
        try {
            frame.ReadProcessExtra(data => {
                if (data.Processes is null || data.ProcessCount > 1_000_000) return;
                for (uint i = 0; i < data.ProcessCount; ++i) {
                    var item = data.Processes[i];
                    extras[item.Pid] = (item, data.Extensions is null ? null : data.Extensions[i]);
                }
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        frame.Read(view => {
            var data = view.Processes;
            if (data.ProcessCount > 1_000_000 || data.ProcessCount != 0 && data.Processes is null) throw new McpDataException("The process sample is damaged.");
            var rows = new ProcessRow[data.ProcessCount];
            for (uint i = 0; i < rows.Length; ++i) {
                ref readonly var p = ref data.Processes[i];
                ProcessExtraInfo? extra = null; ProcessExtensionInfo? extension = null;
                if (extras.TryGetValue(p.Pid, out var found)) { extra = found.Extra; extension = found.Extension; }
                rows[i] = new ProcessRow(p.Pid, p.ParentPid, Copy(p.Name), p.Threads, p.Handles, p.Flags, p.WorkingSetBytes, p.PrivateBytes, p.Kernel100ns, p.User100ns,
                    p.CpuPercent, p.ReadIoBytesPerSecond, p.WriteIoBytesPerSecond, extra, extension);
            }
            result = new ProcessSet(data.WallTimeUnixNs, AgeMs(data.MeasuredAtNs), data.LogicalProcessors, Copy(data.CpuModel), data.CpuPercent, data.Memory, measurements,
                efficiency, power, rows, Copy(view.ProcessError) is { Length: > 0 } error ? error : null);
        });
        return result!;
    }

    public unsafe ResourceSet Resources()
    {
        Start();
        var frame = resourceFrame ?? throw new McpDataException("The first sample of devices is not available yet. Ask again in a few seconds.");
        var meta = new Dictionary<string, ResourceMeasurements>(StringComparer.Ordinal);
        try {
            frame.ReadMeasurements(data => {
                if ((data.Flags & FrameFlags.ResourceData) == 0 || data.Resources is null) return;
                for (uint i = 0; i < data.ResourceCount; ++i) meta[Copy(data.Resources[i].ResourceId)] = data.Resources[i];
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        var gpus = new List<GpuRow>(); var batteries = new List<BatteryRow>(); var facts = new List<FactRow>();
        var sensors = new Dictionary<string, GpuSensorInfo>(StringComparer.Ordinal);
        try {
            frame.ReadSensors(data => {
                for (uint i = 0; data.Gpus is not null && i < Math.Min(data.GpuCount, 256u); ++i) sensors[Copy(data.Gpus[i].ResourceId)] = data.Gpus[i];
                for (uint i = 0; data.Batteries is not null && i < Math.Min(data.BatteryCount, 64u); ++i) {
                    var b = data.Batteries[i];
                    batteries.Add(new BatteryRow(Copy(b.ResourceId), b.State, b.Flags, b.RemainingSeconds, b.WearPercent, b.CycleCount, b.FullChargeWattHours, b.DesignWattHours));
                }
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        try {
            frame.ReadGpu(data => {
                for (uint i = 0; data.Gpus is not null && i < Math.Min(data.GpuCount, 256u); ++i) {
                    var g = data.Gpus[i];
                    var engines = new GpuEngineRow[g.Engines is null ? 0 : Math.Min(g.EngineCount, 64u)];
                    for (int e = 0; e < engines.Length; ++e) engines[e] = new GpuEngineRow(Copy(g.Engines[e].Id), Copy(g.Engines[e].Name), g.Engines[e].Utilization);
                    string id = Copy(g.ResourceId);
                    gpus.Add(new GpuRow(id, g.SharedCapacity, g.Temperature, engines, sensors.TryGetValue(id, out var s) ? s : null));
                }
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
        AddFacts(frame, facts, process: false);
        if (processFrame is { } other && !ReferenceEquals(other, frame)) AddFacts(other, facts, process: true);
        ResourceSet? result = null;
        frame.Read(view => {
            var data = view.Resources;
            if (data.ResourceCount > 100_000 || data.ResourceCount != 0 && data.Resources is null) throw new McpDataException("The device sample is damaged.");
            var rows = new ResourceRow[data.ResourceCount];
            for (uint i = 0; i < rows.Length; ++i) {
                ref readonly var item = ref data.Resources[i];
                string id = Copy(item.Id);
                MeasurementMetadata? primary = null, secondary = null, tertiary = null, capacity = null;
                if (meta.TryGetValue(id, out var m)) { primary = m.Primary; secondary = m.Secondary; tertiary = m.Tertiary; capacity = m.Capacity; }
                rows[i] = new ResourceRow(item.Kind, id, Copy(item.Title), Copy(item.Description), Copy(item.Status), item.Capacity, item.Primary, item.Secondary, item.Tertiary,
                    primary, secondary, tertiary, capacity);
            }
            long age = AgeMs(data.MeasuredAtNs);
            result = new ResourceSet(age < 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000 - age * 1_000_000, age, rows, [.. gpus], [.. batteries], [.. facts], data.Flags,
                Copy(view.ResourceError) is { Length: > 0 } error ? error : null);
        });
        return result!;
    }

    private static unsafe void AddFacts(NativeFrame frame, List<FactRow> facts, bool process)
    {
        try {
            frame.ReadHardware(data => {
                for (uint i = 0; data.Facts is not null && i < Math.Min(data.FactCount, 20_000u); ++i) {
                    var fact = data.Facts[i];
                    string id = Copy(fact.ResourceId);
                    bool processScope = id is "cpu" or "memory" or "board";
                    if (processScope == process) facts.Add(new FactRow(id, Copy(fact.Name), Copy(fact.Value)));
                }
            });
        } catch (Exception error) when (error is EntryPointNotFoundException or NativeMonitorException) { }
    }

    // ---- services and startup ----

    public unsafe ServiceRow[] Services()
    {
        lastUse = Environment.TickCount64;
        if (services is null) {
            var opened = NativeServices.Open();
            try { opened.SetActive(true); } catch { opened.Dispose(); throw; }
            services = opened;
        }
        var clock = Stopwatch.StartNew();
        for (;;) {
            var next = services.Read();
            if (next is not null) { serviceFrame?.Dispose(); serviceFrame = next; }
            if (serviceFrame is not null || clock.ElapsedMilliseconds > 5000) break;
            Thread.Sleep(50);
        }
        var frame = serviceFrame ?? throw new McpDataException("The list of services is not available yet. Ask again in a few seconds.");
        ServiceRow[]? rows = null;
        frame.Read(view => {
            var data = view.Data;
            if ((view.Flags & ServiceFrameFlags.Data) == 0 || data.ServiceCount > 100_000 || data.ServiceCount != 0 && data.Services is null) {
                string error = Copy(view.Error);
                throw new McpDataException(error.Length > 0 ? "Windows did not return the list of services: " + McpPrivacy.Text(error) : "Windows did not return the list of services.");
            }
            rows = new ServiceRow[data.ServiceCount];
            for (uint i = 0; i < rows.Length; ++i) {
                ref readonly var s = ref data.Services[i];
                var dependencies = new string[s.Config.Dependencies is null ? 0 : Math.Min(s.Config.DependencyCount, 64u)];
                for (int d = 0; d < dependencies.Length; ++d) dependencies[d] = Copy(s.Config.Dependencies[d]);
                rows[i] = new ServiceRow(Copy(s.Name), Copy(s.Title), s.State, s.Pid, s.Type, s.Config.Error, s.Config.StartType, s.Config.Delayed != 0,
                    Copy(s.Config.Account), Copy(s.Config.Group), Copy(s.Config.Command), dependencies);
            }
        });
        return rows!;
    }

    public StartupRow[] Startup()
    {
        lastUse = Environment.TickCount64;
        var items = NativeStartup.Read();
        var rows = new StartupRow[items.Length];
        for (int i = 0; i < rows.Length; ++i)
            rows[i] = new StartupRow(items[i].Source, items[i].State, items[i].ChangedFileTime, items[i].Name, items[i].Command, items[i].Location, items[i].Target);
        return rows;
    }

    // ---- history on disk ----

    private NativeHistoryStore? Store()
    {
        lastUse = Environment.TickCount64;
        if (store is not null) return store;
        string path = Path.Combine(folder, "history");
        if (!Directory.Exists(path)) return null;
        try { store = NativeHistoryStore.Open(path, create: false); }
        catch (NativeHistoryStoreException) { return null; }
        return store;
    }

    /// <summary>A short stable name of a series that does not reveal the device path it is kept under.</summary>
    internal static string SeriesId(HistorySeriesKey key)
    {
        uint hash = 2166136261;
        foreach (char letter in string.Create(CultureInfo.InvariantCulture, $"{(uint)key.Channel}|{key.Group}|{key.Index}|{key.ResourceId}|{key.DetailId}")) { hash ^= letter; hash *= 16777619; }
        return "s" + hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    public HistoryInfoRow? HistoryInfo()
    {
        var opened = Store();
        if (opened is null) return null;
        var info = opened.GetInfo();
        return info.Days == 0 ? null : new HistoryInfoRow(info.FirstMs, info.LastMs, info.Days, null);
    }

    public SeriesRow[] HistorySeries(long fromMs, long toMs)
    {
        var opened = Store();
        if (opened is null) return [];
        var list = opened.QuerySeries(fromMs, toMs);
        var rows = new SeriesRow[list.Length];
        for (int i = 0; i < rows.Length; ++i) rows[i] = new SeriesRow(SeriesId(list[i].Key), list[i].Key.Channel, list[i].Key.ResourceId, list[i].Name);
        return rows;
    }

    public SeriesData? HistoryRead(string seriesId, long fromMs, long toMs, int buckets)
    {
        var opened = Store();
        if (opened is null) return null;
        HistorySeriesKey? key = null;
        foreach (var item in opened.QuerySeries(fromMs, toMs)) if (SeriesId(item.Key) == seriesId) { key = item.Key; break; }
        if (key is not { } found) return null;
        var native = new HistoryBucket[buckets];
        opened.ReadSeries(found, fromMs, toMs, native);
        var rows = new BucketRow[native.Length];
        for (int i = 0; i < rows.Length; ++i) rows[i] = new BucketRow(native[i].State, native[i].SampleState, native[i].Minimum, native[i].Maximum, native[i].Average, native[i].CoveragePermille);
        var gaps = opened.ReadGaps(fromMs, toMs, Math.Max(60_000, (toMs - fromMs) / buckets), 50, out bool truncated);
        var gapRows = new GapRow[gaps.Length];
        for (int i = 0; i < gapRows.Length; ++i) gapRows[i] = new GapRow(gaps[i].StartMs, gaps[i].EndMs, gaps[i].Reason);
        return new SeriesData(rows, gapRows, truncated);
    }

    public HistoryProcessResult? HistoryProcessesAt(long atMs, long toleranceMs) => Store()?.QueryProcessesAt(atMs, toleranceMs);

    public HistoryProcessResult? HistoryTopProcesses(long fromMs, long toMs, ushort metric, HistoryProcessOrder order, uint limit)
        => Store()?.QueryTopProcesses(fromMs, toMs, metric, order, limit);

    // ---- application history ----

    public AppUsageSet AppHistory(DateTime fromUtc, DateTime toUtc)
    {
        lastUse = Environment.TickCount64;
        List<NksTaskMgr.WinUI.AppUsage> usage;
        try { usage = NksTaskMgr.WinUI.AppHistory.Read(fromUtc, toUtc); }
        catch (System.ComponentModel.Win32Exception error) { throw new McpDataException("Windows did not allow reading the application history (error " + error.NativeErrorCode + ")."); }
        var rows = new AppUsageRow[usage.Count];
        for (int i = 0; i < rows.Length; ++i) rows[i] = new AppUsageRow(usage[i].Identity, usage[i].Kind, usage[i].Cycles, usage[i].Sent, usage[i].Received, usage[i].Metered);
        return new AppUsageSet(fromUtc, toUtc, NksTaskMgr.WinUI.AppHistory.CyclesPerSecond(), rows);
    }
}
