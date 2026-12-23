using System.Globalization;
using System.Text.Json;
using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>One tool: what the client sees in tools/list and the code that answers a call. Every tool only reads.</summary>
internal sealed record ToolDef(string Name, string Title, string Description, string Schema, string[] Arguments, Action<ToolArgs, IMcpData, Utf8JsonWriter> Run);

/// <summary>The tools of the server. They read through <see cref="IMcpData"/> and write JSON; nothing here changes the computer.</summary>
internal static class McpTools
{
    private const string Reading = " Numbers carry their unit in the field name. A value that could not be measured is left out and named in \"missing\" with the reason "
        + "(first-sample: a rate needs a second sample, unavailable, access-denied, unsupported on this Windows, stale, error, gap); it is never written as zero. "
        + "Command lines, account names, addresses, connections, serial numbers and window titles are never included, and paths below a user profile start with %USERPROFILE%.";
    private static readonly string[] ProcessSorts = ["cpu", "memory", "privateMemory", "io", "network", "handles", "threads", "pid", "name"];
    private static readonly string[] HistoryMetrics = ["cpu", "memory", "privateMemory", "readRate", "writeRate", "networkRate", "gpu"];

    private const string WindowProperties = "\"from\":{\"type\":\"string\",\"description\":\"Start, ISO 8601 UTC, for example 2026-01-31T08:00:00Z.\"},"
        + "\"to\":{\"type\":\"string\",\"description\":\"End, ISO 8601 UTC. Default: now.\"},"
        + "\"lastMinutes\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"The last N minutes up to now, instead of from and to.\"}";

    internal static readonly ToolDef[] All = [
        new("system_overview", "System overview",
            "Load of this computer right now: processor, memory, disks, network adapters, GPUs and batteries, each with its unit and the state of every value." + Reading,
            """{"type":"object","properties":{},"additionalProperties":false}""", [], SystemOverview),
        new("processes", "Processes",
            "Running processes from the newest sample, sorted and limited. Rates need two samples, so a process seen for the first time has no rate yet. cpuPercent follows \"cpuPercentBasis\" in the answer." + Reading,
            """{"type":"object","properties":{"sort":{"type":"string","enum":["cpu","memory","privateMemory","io","network","handles","threads","pid","name"],"default":"cpu"},"limit":{"type":"integer","minimum":1,"maximum":200,"default":25},"nameContains":{"type":"string","maxLength":64,"description":"Keep processes whose name contains this text, any letter case."}},"additionalProperties":false}""",
            ["sort", "limit", "nameContains"], Processes),
        new("process", "One process",
            "Details of one process by PID from the newest sample: memory, counters, priority, session number and the services it hosts." + Reading,
            """{"type":"object","properties":{"pid":{"type":"integer","minimum":0,"description":"Process ID."}},"required":["pid"],"additionalProperties":false}""",
            ["pid"], Process),
        new("services", "Services",
            "Windows services with state, start type and the program that runs them (without arguments and account)." + Reading,
            """{"type":"object","properties":{"state":{"type":"string","enum":["all","running","stopped"],"default":"all"},"nameContains":{"type":"string","maxLength":64,"description":"Keep services whose name or display name contains this text."},"limit":{"type":"integer","minimum":1,"maximum":500,"default":100}},"additionalProperties":false}""",
            ["state", "nameContains", "limit"], Services),
        new("startup_entries", "Startup entries",
            "Programs that start with Windows or at sign-in: Run keys, Startup folders and scheduled tasks, with their enabled state. Packaged (Store) app startup tasks are not included." + Reading,
            """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":500,"default":200}},"additionalProperties":false}""",
            ["limit"], StartupEntries),
        new("hardware", "Hardware summary",
            "Processor, memory, board, disks, GPUs, network adapters and batteries as the system describes them. The names of facts are the labels the application uses and may be in Czech. Serial numbers, addresses and network names are left out." + Reading,
            """{"type":"object","properties":{},"additionalProperties":false}""", [], Hardware),
        new("history_series", "History of a quantity",
            "Quantities recorded on disk (processor, memory, disks, network, GPU, power) and their course over a time range. Without \"series\" it lists what was recorded in the range; with a series id from that list it returns up to maxPoints averages, minimums and maximums, and the periods when the computer slept, was off or the application did not run." + Reading,
            "{\"type\":\"object\",\"properties\":{\"series\":{\"type\":\"string\",\"description\":\"Series id from the list; omit to list.\"},\"maxPoints\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":240,\"default\":48}," + WindowProperties + "},\"additionalProperties\":false}",
            ["series", "maxPoints", "from", "to", "lastMinutes"], HistorySeries),
        new("history_processes", "History of processes",
            "Processes recorded on disk: the state at one moment (\"at\"), or the heaviest ones over a range ranked by a metric." + Reading,
            "{\"type\":\"object\",\"properties\":{\"at\":{\"type\":\"string\",\"description\":\"One moment, ISO 8601 UTC; the nearest recorded frame is used.\"},\"toleranceSeconds\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":3600,\"default\":30},"
            + "\"metric\":{\"type\":\"string\",\"enum\":[\"cpu\",\"memory\",\"privateMemory\",\"readRate\",\"writeRate\",\"networkRate\",\"gpu\"],\"default\":\"cpu\"},\"order\":{\"type\":\"string\",\"enum\":[\"total\",\"average\",\"maximum\"],\"default\":\"average\"},\"limit\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100,\"default\":15},"
            + WindowProperties + "},\"additionalProperties\":false}",
            ["at", "toleranceSeconds", "metric", "order", "limit", "from", "to", "lastMinutes"], HistoryProcesses),
        new("app_history", "Application history",
            "Processor time and network traffic of applications over the last days, from the System Resource Usage Monitor of Windows (the same source as the App history of Task Manager). It can fail when Windows does not allow the read." + Reading,
            """{"type":"object","properties":{"days":{"type":"integer","minimum":1,"maximum":30,"default":30},"sort":{"type":"string","enum":["cpu","network","metered"],"default":"cpu"},"limit":{"type":"integer","minimum":1,"maximum":200,"default":25}},"additionalProperties":false}""",
            ["days", "sort", "limit"], AppHistoryTool)
    ];

    internal static ToolDef? Find(string name)
    {
        foreach (var tool in All) if (tool.Name == name) return tool;
        return null;
    }

    private static string IsoNs(long unixNs) => unixNs > 0 ? McpJson.Iso(unixNs / 1_000_000) : "";

    private static void Header(Obj root, long measuredNs, long ageMs, string? error)
    {
        if (measuredNs > 0) root.Literal("measuredAt", IsoNs(measuredNs));
        if (ageMs >= 0) root.Num("sampleAgeSeconds", Math.Round(ageMs / 1000.0, 1));
        if (!string.IsNullOrEmpty(error)) root.Str("sampleError", error);
    }

    // ---- system_overview ----

    private static void SystemOverview(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        var p = data.Processes();
        var r = data.Resources();
        var o = new Obj(w).Begin();
        Header(o, p.MeasuredAtUnixNs, p.AgeMs, p.Error);
        o.Num("uptimeSeconds", Environment.TickCount64 / 1000);
        if (r.MeasuredAtUnixNs > 0) o.Num("resourceSampleAgeSeconds", Math.Round(r.AgeMs / 1000.0, 1));
        if (!string.IsNullOrEmpty(r.Error)) o.Str("resourceError", r.Error);

        var cpu = new Obj(w).Begin("cpu");
        cpu.Str("model", p.CpuModel);
        cpu.Int("logicalProcessors", p.LogicalProcessors);
        cpu.Num("utilizationPercent", p.Cpu);
        if (p.Measurements is { } m) cpu.Literal("utilizationBasis", McpJson.NormalizationName(m.SystemCpu.Normalization));
        cpu.Num("packagePowerWatts", p.CpuPower);
        var classes = new SortedSet<ushort>();
        foreach (ushort value in p.ProcessorEfficiency) if (value != SensorData.UnknownEfficiency) classes.Add(value);
        if (classes.Count > 0) cpu.Bool("hybrid", classes.Count > 1);
        cpu.End();

        var memory = new Obj(w).Begin("memory");
        var mem = p.Memory;
        memory.Num("installedBytes", mem.InstalledBytes, mem.State);
        memory.Num("physicalBytes", mem.PhysicalBytes, mem.State);
        memory.Num("availableBytes", mem.AvailableBytes, mem.State);
        if (mem.State == SampleState.Valid && mem.PhysicalBytes >= mem.AvailableBytes) memory.Num("usedBytes", mem.PhysicalBytes - mem.AvailableBytes);
        else memory.Missing("usedBytes", Obj.Reason(mem.State == SampleState.Valid ? SampleState.Error : mem.State));
        memory.Num("committedBytes", mem.CommittedBytes, mem.State);
        memory.Num("commitLimitBytes", mem.CommitLimitBytes, mem.State);
        memory.Num("cacheBytes", mem.CacheBytes, mem.State);
        memory.Num("pagedPoolBytes", mem.PagedPoolBytes, mem.State);
        memory.Num("nonpagedPoolBytes", mem.NonpagedPoolBytes, mem.State);
        memory.Num("pageFileBytes", mem.PageFileBytes, mem.PageFileState);
        memory.Num("pageFileUsedBytes", mem.PageFileUsedBytes, mem.PageFileState);
        memory.Num("pageFilePeakBytes", mem.PageFilePeakBytes, mem.PageFileState);
        memory.Num("modifiedBytes", mem.ModifiedBytes, mem.ListState);
        memory.Num("standbyBytes", mem.StandbyBytes, mem.ListState);
        memory.Num("freeBytes", mem.FreeBytes, mem.ListState);
        memory.Num("compressedBytes", mem.CompressedBytes, mem.CompressedState);
        memory.End();

        w.WriteStartArray("devices");
        int disks = 0, adapters = 0, batteries = 0, inactive = 0;
        foreach (var resource in r.Resources) {
            if (resource.Kind is ResourceKind.Cpu or ResourceKind.Memory) continue;
            if (resource.Kind == ResourceKind.Network && !ShowAdapter(resource)) { ++inactive; continue; }
            var d = new Obj(w).Begin();
            switch (resource.Kind) {
                case ResourceKind.Disk:
                    d.Literal("kind", "disk"); d.Str("name", resource.Title.Length > 0 ? resource.Title : "Disk " + ++disks); d.Str("model", resource.Description);
                    d.Num("activeTimePercent", resource.Primary); d.Num("readBytesPerSecond", resource.Secondary); d.Num("writeBytesPerSecond", resource.Tertiary);
                    break;
                case ResourceKind.Gpu: {
                    d.Literal("kind", "gpu"); d.Str("name", resource.Title); d.Str("adapter", resource.Description);
                    d.Num("utilizationPercent", resource.Primary); d.Literal("utilizationBasis", McpJson.NormalizationName(MeasurementNormalization.BusiestGpuEngine));
                    d.Num("dedicatedMemoryUsedBytes", resource.Secondary); d.Num("sharedMemoryUsedBytes", resource.Tertiary);
                    if (resource.Capacity > 0) d.Num("dedicatedMemoryBytes", resource.Capacity);
                    var gpu = Array.Find(r.Gpus, item => item.ResourceId == resource.Id);
                    if (gpu is not null) {
                        if (gpu.SharedCapacity > 0) d.Num("sharedMemoryBytes", gpu.SharedCapacity);
                        d.Num("temperatureCelsius", gpu.Temperature);
                        if (gpu.Sensors is { } sensors) {
                            d.Num("fanRpm", sensors.FanRpm); d.Num("fanPercent", sensors.FanPercent); d.Num("powerPercentOfLimit", sensors.PowerPercent);
                            d.Num("engineClockMhz", sensors.EngineClockMhz); d.Num("memoryClockMhz", sensors.MemoryClockMhz);
                        }
                        d.W.WriteStartArray("engines");
                        int engines = 0;
                        foreach (var engine in gpu.Engines) {
                            if (++engines > 16) break;
                            var e = new Obj(w).Begin(); e.Str("name", engine.Name); e.Num("utilizationPercent", engine.Utilization); e.End();
                        }
                        d.W.WriteEndArray();
                    }
                    break;
                }
                case ResourceKind.Network:
                    d.Literal("kind", "network"); d.Literal("name", "Network adapter " + ++adapters); WriteAdapter(d, resource, r.Facts);
                    d.Num("receiveBitsPerSecond", resource.Primary); d.Num("sendBitsPerSecond", resource.Secondary);
                    if (resource.Capacity > 0) d.Num("linkSpeedBitsPerSecond", resource.Capacity);
                    break;
                case ResourceKind.Battery: {
                    d.Literal("kind", "battery"); d.Literal("name", "Battery " + ++batteries);
                    d.Num("chargePercent", resource.Primary); d.Num("powerWatts", resource.Secondary);
                    var battery = Array.Find(r.Batteries, item => item.ResourceId == resource.Id);
                    if (battery is not null) WriteBattery(d, battery);
                    break;
                }
                default: d.Literal("kind", "other"); d.Str("name", resource.Title); break;
            }
            if (resource.Kind != ResourceKind.Network && StatusText(resource.Status) is { Length: > 0 } status && status != "connected") d.Literal("status", status);
            d.End();
        }
        w.WriteEndArray();
        if (inactive > 0) o.Num("inactiveVirtualAdaptersLeftOut", inactive);
        o.End();
    }

    private static string NetworkClass(ResourceRow resource) => resource.Title.StartsWith("VPN", StringComparison.Ordinal) ? "vpn"
        : resource.Title.StartsWith("Virtu", StringComparison.Ordinal) ? "virtual" : "physical";

    /// <summary>A virtual or VPN adapter that is not connected says nothing a client needs.</summary>
    private static bool ShowAdapter(ResourceRow resource) => NetworkClass(resource) == "physical" || StatusText(resource.Status) == "connected";

    /// <summary>The class and link of an adapter. The name of a VPN connection is chosen by the user and is left out.</summary>
    private static void WriteAdapter(Obj d, ResourceRow resource, FactRow[] facts)
    {
        string adapterClass = NetworkClass(resource);
        if (adapterClass != "vpn" && !UserNamedLink(resource, facts)) d.Str("adapter", resource.Description);
        d.Literal("class", adapterClass);
        d.Literal("link", StatusText(resource.Status));
    }

    /// <summary>
    /// A tunnel or PPP interface is described by the name its user gave the connection. Windows may tell only a moment
    /// after such an interface appeared that it is a VPN connection, so its description never leaves, marked or not.
    /// </summary>
    private static bool UserNamedLink(ResourceRow resource, FactRow[] facts)
    {
        const string ppp = "23", tunnel = "131";
        foreach (var fact in facts)
            if (fact.ResourceId == resource.Id && fact.Name == "Typ rozhraní Windows") return fact.Value is ppp or tunnel;
        // Without the type nothing says that the description is that of hardware.
        return true;
    }

    private static string StatusText(string status) => status switch {
        "Připojeno" => "connected", "Odpojeno" => "disconnected", "Měření nedostupné" => "measurement unavailable",
        "Inventář není aktuální" => "inventory out of date", "Zastaralá data" => "stale", _ => ""
    };

    private static void WriteBattery(Obj d, BatteryRow battery)
    {
        d.Literal("state", battery.State switch { BatteryState.Charging => "charging", BatteryState.Discharging => "discharging", BatteryState.NotCharging => "not charging", _ => "unknown" });
        d.Bool("onMains", (battery.Flags & BatteryFlags.OnLine) != 0);
        d.Bool("critical", (battery.Flags & BatteryFlags.Critical) != 0);
        d.Num("remainingSeconds", battery.RemainingSeconds); d.Num("wearPercent", battery.WearPercent); d.Num("chargeCycles", battery.CycleCount);
        d.Num("fullChargeWattHours", battery.FullChargeWattHours); d.Num("designWattHours", battery.DesignWattHours);
    }

    // ---- processes ----

    private static double? SortValue(ProcessRow row, string sort) => sort switch {
        "cpu" => Valid(row.Cpu), "memory" => row.WorkingSetBytes, "privateMemory" => row.PrivateBytes,
        "io" => Valid(row.ReadRate) is { } read && Valid(row.WriteRate) is { } write ? read + write : null,
        "network" => row.Extension is { State: SampleState.Valid } extension ? Valid(extension.NetworkBytesPerSecond) : null,
        "handles" => row.Handles, "threads" => row.Threads, "pid" => row.Pid, _ => null
    };

    private static double? Valid(Metric metric) => metric.State == SampleState.Valid && double.IsFinite(metric.Value) ? metric.Value : null;

    private static void Processes(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        string sort = args.Choice("sort", ProcessSorts, "cpu");
        int limit = args.Int("limit", 25, 1, 200);
        string? filter = args.String("nameContains", 64);
        var set = data.Processes();
        var matched = new List<ProcessRow>(set.Rows.Length);
        foreach (var candidate in set.Rows)
            if (string.IsNullOrEmpty(filter) || candidate.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) matched.Add(candidate);
        if (sort == "name") matched.Sort((a, b) => { int c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); return c != 0 ? c : a.Pid.CompareTo(b.Pid); });
        else if (sort == "pid") matched.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        else matched.Sort((a, b) => {
            double? x = SortValue(a, sort), y = SortValue(b, sort);
            if (x is null || y is null) return x is null ? (y is null ? a.Pid.CompareTo(b.Pid) : 1) : -1;
            int c = y.Value.CompareTo(x.Value);
            return c != 0 ? c : a.Pid.CompareTo(b.Pid);
        });
        var o = new Obj(w).Begin();
        Header(o, set.MeasuredAtUnixNs, set.AgeMs, set.Error);
        o.Int("logicalProcessors", set.LogicalProcessors);
        if (set.Measurements is { } m) o.Literal("cpuPercentBasis", McpJson.NormalizationName(m.ProcessCpu.Normalization));
        o.Num("totalProcesses", set.Rows.Length);
        o.Num("matched", matched.Count);
        int returned = Math.Min(limit, matched.Count);
        o.Num("returned", returned);
        o.Literal("sort", sort);
        w.WriteStartArray("processes");
        var row = new Obj(w);
        for (int i = 0; i < returned; ++i) { row.Begin(); WriteProcess(row, matched[i], false); row.End(); }
        w.WriteEndArray();
        o.End();
    }

    private static void WriteProcess(Obj o, ProcessRow p, bool detail)
    {
        o.Int("pid", p.Pid); o.Int("parentPid", p.ParentPid); o.Str("name", p.Name);
        o.Int("threads", p.Threads); o.Int("handles", p.Handles);
        o.Num("workingSetBytes", p.WorkingSetBytes); o.Num("privateBytes", p.PrivateBytes);
        o.Num("cpuPercent", p.Cpu); o.Num("readBytesPerSecond", p.ReadRate); o.Num("writeBytesPerSecond", p.WriteRate);
        if (p.Extension is { } extension) {
            if (extension.State == SampleState.Valid) o.Num("networkBytesPerSecond", extension.NetworkBytesPerSecond);
            else o.Missing("networkBytesPerSecond", "unavailable");
            if (detail) {
                if (extension.State == SampleState.Valid) {
                    o.Num("diskReadBytesPerSecond", extension.DiskReadBytesPerSecond); o.Num("diskWriteBytesPerSecond", extension.DiskWriteBytesPerSecond);
                    o.Num("contextSwitchesPerSecond", extension.ContextSwitchesPerSecond);
                } else { o.Missing("diskReadBytesPerSecond", "unavailable"); o.Missing("diskWriteBytesPerSecond", "unavailable"); o.Missing("contextSwitchesPerSecond", "unavailable"); }
            }
        } else o.Missing("networkBytesPerSecond", "unavailable");
        if (!detail) return;
        o.Num("kernelSeconds", Math.Round(p.Kernel100ns / 1e7, 2)); o.Num("userSeconds", Math.Round(p.User100ns / 1e7, 2));
        o.Bool("suspended", (p.Flags & 1) != 0); o.Bool("efficiencyMode", (p.Flags & 2) != 0);
        if (p.Extra is { } extra) {
            o.Num("privateWorkingSetBytes", extra.PrivateWorkingSetBytes); o.Num("peakWorkingSetBytes", extra.PeakWorkingSetBytes);
            o.Num("pagedPoolBytes", extra.PagedPoolBytes); o.Num("nonpagedPoolBytes", extra.NonpagedPoolBytes);
            o.Num("pageFaults", (ulong)extra.PageFaults); o.Int("sessionId", extra.SessionId); o.Num("basePriority", (long)extra.BasePriority);
            o.Num("readOperations", extra.ReadOperations); o.Num("writeOperations", extra.WriteOperations); o.Num("otherOperations", extra.OtherOperations);
        } else o.Missing("details", "unavailable");
    }

    private static void Process(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        int pid = args.Int("pid", -1, 0, int.MaxValue);
        if (pid < 0) throw new McpToolException("'pid' is required.");
        var set = data.Processes();
        var row = Array.Find(set.Rows, item => item.Pid == (uint)pid) ?? throw new McpToolException($"No process with PID {pid} in the newest sample; it may have ended.");
        var o = new Obj(w).Begin();
        Header(o, set.MeasuredAtUnixNs, set.AgeMs, set.Error);
        if (set.Measurements is { } m) o.Literal("cpuPercentBasis", McpJson.NormalizationName(m.ProcessCpu.Normalization));
        if (Array.Find(set.Rows, item => item.Pid == row.ParentPid && item.Pid != row.Pid) is { } parent) o.Str("parentName", parent.Name);
        WriteProcess(o, row, true);
        try {
            var hosted = new List<string>();
            foreach (var service in data.Services()) if (service.Pid == row.Pid && row.Pid != 0) hosted.Add(service.Name);
            o.W.WriteStartArray("hostedServices");
            for (int i = 0; i < Math.Min(hosted.Count, 50); ++i) o.W.WriteStringValue(McpPrivacy.Text(hosted[i]));
            o.W.WriteEndArray();
        } catch (Exception error) when (error is McpDataException or DllNotFoundException or EntryPointNotFoundException or NativeMonitorException) {
            o.Missing("hostedServices", "unavailable");
        }
        o.End();
    }

    // ---- services and startup ----

    private static string ServiceState(uint state) => state switch {
        1 => "stopped", 2 => "start pending", 3 => "stop pending", 4 => "running", 5 => "continue pending", 6 => "pause pending", 7 => "paused", _ => "unknown"
    };

    private static void Services(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        string state = args.Choice("state", ["all", "running", "stopped"], "all");
        string? filter = args.String("nameContains", 64);
        int limit = args.Int("limit", 100, 1, 500);
        var all = data.Services();
        var matched = new List<ServiceRow>();
        foreach (var service in all) {
            if (state == "running" && service.State != 4 || state == "stopped" && service.State != 1) continue;
            if (!string.IsNullOrEmpty(filter) && !service.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !service.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            matched.Add(service);
        }
        matched.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var o = new Obj(w).Begin();
        o.Num("totalServices", all.Length); o.Num("matched", matched.Count); o.Num("returned", Math.Min(limit, matched.Count));
        w.WriteStartArray("services");
        var row = new Obj(w);
        for (int i = 0; i < Math.Min(limit, matched.Count); ++i) {
            var s = matched[i];
            row.Begin(); row.Str("name", s.Name); row.Str("displayName", s.DisplayName); row.Literal("state", ServiceState(s.State));
            if (s.Pid != 0) row.Int("pid", s.Pid);
            row.Literal("type", (s.Type & 0x10) != 0 ? "own-process" : (s.Type & 0x20) != 0 ? "shared-process" : (s.Type & 0x3) != 0 ? "driver" : "other");
            if (s.ConfigError == 0) {
                row.Literal("startType", s.StartType switch { 0 => "boot", 1 => "system", 2 => s.Delayed ? "automatic-delayed" : "automatic", 3 => "manual", 4 => "disabled", _ => "unknown" });
                if (McpPrivacy.Executable(s.Command) is { Length: > 0 } executable) row.Str("executable", executable);
                if (s.Group.Length > 0) row.Str("group", s.Group);
                if (s.Dependencies.Length > 0) {
                    row.W.WriteStartArray("dependsOn");
                    for (int d = 0; d < Math.Min(s.Dependencies.Length, 20); ++d) row.W.WriteStringValue(McpPrivacy.Text(s.Dependencies[d]));
                    row.W.WriteEndArray();
                }
            } else row.Missing("configuration", s.ConfigError == 5 ? "access-denied" : "unavailable");
            row.End();
        }
        w.WriteEndArray();
        o.End();
    }

    private static string StartupSourceName(StartupSource source) => source switch {
        StartupSource.UserRun => "registry-user-run", StartupSource.UserRunOnce => "registry-user-runonce", StartupSource.MachineRun => "registry-machine-run",
        StartupSource.MachineRunOnce => "registry-machine-runonce", StartupSource.MachineRun32 => "registry-machine-run-32bit",
        StartupSource.MachineRunOnce32 => "registry-machine-runonce-32bit", StartupSource.UserFolder => "folder-user-startup",
        StartupSource.CommonFolder => "folder-all-users-startup", StartupSource.ScheduledTask => "scheduled-task", _ => "packaged-app"
    };

    private static void StartupEntries(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        int limit = args.Int("limit", 200, 1, 500);
        var items = data.Startup();
        var o = new Obj(w).Begin();
        o.Num("total", items.Length); o.Num("returned", Math.Min(limit, items.Length));
        w.WriteStartArray("entries");
        var row = new Obj(w);
        for (int i = 0; i < Math.Min(limit, items.Length); ++i) {
            var item = items[i];
            row.Begin(); row.Str("name", item.Name); row.Literal("source", StartupSourceName(item.Source));
            row.Literal("state", item.State switch { StartupState.Enabled => "enabled", StartupState.Disabled => "disabled", _ => "run-once" });
            if (McpPrivacy.Executable(item.Command) is { Length: > 0 } executable) row.Str("executable", executable);
            if (item.Target.Length > 0 && McpPrivacy.Executable(item.Target) is { Length: > 0 } target) row.Str("target", target);
            if (item.Location.Length > 0) row.Str("location", item.Location);
            if (item.ChangedFileTime > 0 && item.ChangedFileTime < long.MaxValue / 2) {
                try { row.Literal("changedAt", McpJson.Iso(DateTime.FromFileTimeUtc((long)item.ChangedFileTime).Subtract(DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond)); }
                catch (ArgumentOutOfRangeException) { }
            }
            row.End();
        }
        w.WriteEndArray();
        o.End();
    }

    // ---- hardware ----

    private static readonly Dictionary<string, string> FactNames = new(StringComparer.Ordinal) {
        ["Fyzická jádra"] = "Physical cores", ["Patice"] = "Sockets", ["Mezipaměť L1"] = "Cache L1", ["Mezipaměť L2"] = "Cache L2", ["Mezipaměť L3"] = "Cache L3",
        ["Virtualizace"] = "Virtualization", ["Základní rychlost (CPUID)"] = "Base speed (CPUID)", ["Maximum (CPUID)"] = "Maximum speed (CPUID)",
        ["Výrobce desky"] = "Board manufacturer", ["Model desky"] = "Board model", ["Verze desky"] = "Board version", ["Výrobce BIOS"] = "BIOS vendor",
        ["Verze BIOS"] = "BIOS version", ["Datum BIOS"] = "BIOS date", ["Výrobce systému"] = "System manufacturer", ["Model systému"] = "System model",
        ["Režim firmwaru"] = "Firmware mode", ["Rozhraní"] = "Interface", ["Typ"] = "Type", ["Kapacita disku"] = "Disk capacity",
        ["Sektor logický / fyzický"] = "Sector logical / physical", ["Teplota"] = "Temperature", ["Rezervní kapacita"] = "Available spare",
        ["Číslo disku"] = "Disk number", ["Stav napájení"] = "Power state", ["Aktualizace SMART / teploty"] = "SMART and temperature update", ["Síla signálu"] = "Signal strength",
        ["Formátovaná kapacita"] = "Formatted capacity", ["Systémový disk"] = "System disk", ["Stránkovací soubor"] = "Page file", ["Verze ovladače"] = "Driver version",
        ["Datum ovladače"] = "Driver date", ["Verze DirectX"] = "DirectX version", ["Umístění"] = "Location",
        ["Rychlost"] = "Current speed", ["Základní rychlost"] = "Base speed", ["Rodina / model / revize"] = "Family / model / stepping", ["Instrukce CPU (CPUID)"] = "Instruction sets (CPUID)",
        ["Použité sloty"] = "Slots used", ["Provedení"] = "Form factor", ["Rychlost RAM"] = "RAM speed", ["Typ paměti"] = "Memory type", ["Chyby média"] = "Media errors",
        ["Fronta požadavků"] = "Request queue", ["Nekorektní vypnutí"] = "Unsafe shutdowns", ["Odezva zápisu"] = "Write latency", ["Odezva čtení"] = "Read latency",
        ["Počet zapnutí"] = "Power cycles", ["Provozní hodiny"] = "Power-on hours", ["Průměrná odezva"] = "Average latency", ["Přečteno celkem"] = "Total read",
        ["Využitá životnost"] = "Wear used", ["Zapsáno celkem"] = "Total written", ["Zdroj stavu"] = "Status source", ["Zápis IOPS"] = "Write IOPS", ["Čtení IOPS"] = "Read IOPS"
    };

    private static string FactValue(string value) => value switch { "Ano" => "yes", "Ne" => "no", "Měření nedostupné" => "unavailable", "Uspaná" => "asleep", _ => McpPrivacy.Text(value) };

    private static void WriteFacts(Obj o, FactRow[] facts, Func<string, bool> accepts, string property = "facts", string? onlyFact = null)
    {
        o.W.WriteStartObject(property);
        foreach (var fact in facts) {
            if (!accepts(fact.ResourceId) || McpPrivacy.SensitiveFact(fact.Name) || fact.Value.Length == 0 || onlyFact is not null && fact.Name != onlyFact) continue;
            o.W.WriteString(FactNames.TryGetValue(fact.Name, out var english) ? english : McpPrivacy.Text(fact.Name), FactValue(fact.Value));
        }
        o.W.WriteEndObject();
    }

    private static void Hardware(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        var p = data.Processes();
        var r = data.Resources();
        var o = new Obj(w).Begin();
        var cpu = new Obj(w).Begin("cpu");
        cpu.Str("model", p.CpuModel); cpu.Int("logicalProcessors", p.LogicalProcessors);
        var classes = new SortedSet<ushort>();
        foreach (ushort value in p.ProcessorEfficiency) if (value != SensorData.UnknownEfficiency) classes.Add(value);
        if (classes.Count > 0) cpu.Bool("hybrid", classes.Count > 1);
        WriteFacts(cpu, r.Facts, id => id == "cpu");
        cpu.End();
        var memory = new Obj(w).Begin("memory");
        memory.Num("installedBytes", p.Memory.InstalledBytes, p.Memory.State);
        WriteFacts(memory, r.Facts, id => id == "memory");
        memory.End();
        var board = new Obj(w).Begin("board");
        WriteFacts(board, r.Facts, id => id == "board");
        board.End();

        w.WriteStartArray("devices");
        int disks = 0, adapters = 0, batteries = 0;
        foreach (var resource in r.Resources) {
            if (resource.Kind is ResourceKind.Cpu or ResourceKind.Memory) continue;
            if (resource.Kind == ResourceKind.Network && !ShowAdapter(resource)) continue;
            var d = new Obj(w).Begin();
            switch (resource.Kind) {
                case ResourceKind.Disk: d.Literal("kind", "disk"); d.Str("name", resource.Title.Length > 0 ? resource.Title : "Disk " + ++disks); d.Str("model", resource.Description); break;
                case ResourceKind.Gpu:
                    d.Literal("kind", "gpu"); d.Str("name", resource.Title); d.Str("adapter", resource.Description);
                    if (resource.Capacity > 0) d.Num("dedicatedMemoryBytes", resource.Capacity);
                    if (Array.Find(r.Gpus, item => item.ResourceId == resource.Id) is { } gpu && gpu.SharedCapacity > 0) d.Num("sharedMemoryBytes", gpu.SharedCapacity);
                    break;
                case ResourceKind.Network:
                    d.Literal("kind", "network"); d.Literal("name", "Network adapter " + ++adapters); WriteAdapter(d, resource, r.Facts);
                    if (resource.Capacity > 0) d.Num("linkSpeedBitsPerSecond", resource.Capacity);
                    break;
                case ResourceKind.Battery:
                    d.Literal("kind", "battery"); d.Literal("name", "Battery " + ++batteries);
                    if (Array.Find(r.Batteries, item => item.ResourceId == resource.Id) is { } battery) WriteBattery(d, battery);
                    break;
                default: d.Literal("kind", "other"); d.Str("name", resource.Title); break;
            }
            string id = resource.Id;
            // A network adapter reports its name, addresses and signal; only the signal strength may leave.
            WriteFacts(d, r.Facts, factId => factId == id, "facts", resource.Kind == ResourceKind.Network ? "Síla signálu" : null);
            d.End();
        }
        w.WriteEndArray();
        o.End();
    }

    // ---- history ----

    private static string KindOf(string resourceId, HashSet<HistoryChannel> channels)
    {
        if (resourceId == "cpu") return "cpu";
        if (resourceId == "memory") return "memory";
        if (channels.Contains(HistoryChannel.Upload)) return "network";
        if (channels.Contains(HistoryChannel.DiskRead) || channels.Contains(HistoryChannel.DiskWrite)) return "disk";
        if (channels.Contains(HistoryChannel.Dedicated) || channels.Contains(HistoryChannel.Shared) || channels.Contains(HistoryChannel.Engine)) return "gpu";
        return resourceId.StartsWith("battery:", StringComparison.Ordinal) ? "battery" : "device";
    }

    private static (string Quantity, string Unit) Meaning(HistoryChannel channel, string kind) => (channel, kind) switch {
        (HistoryChannel.Primary, "cpu") => ("utilization", "percent"), (HistoryChannel.Primary, "memory") => ("used", "bytes"),
        (HistoryChannel.Primary, "network") => ("received", "bitsPerSecond"), (HistoryChannel.Primary, "disk") => ("active time", "percent"),
        (HistoryChannel.Primary, "gpu") => ("utilization of the busiest engine", "percent"), (HistoryChannel.Primary, "battery") => ("charge", "percent"),
        (HistoryChannel.Upload, _) => ("sent", "bitsPerSecond"), (HistoryChannel.DiskRead, _) => ("read rate", "bytesPerSecond"),
        (HistoryChannel.DiskWrite, _) => ("write rate", "bytesPerSecond"), (HistoryChannel.Dedicated, _) => ("dedicated memory used", "bytes"),
        (HistoryChannel.Shared, _) => ("shared memory used", "bytes"), (HistoryChannel.Engine, _) => ("engine utilization", "percent"),
        (HistoryChannel.Processor, _) => ("utilization of one logical processor", "percent"), (HistoryChannel.PageFile, _) => ("page file used", "bytes"),
        (HistoryChannel.Kernel, _) => ("kernel time", "percent"), (HistoryChannel.Power, "gpu") => ("power draw, percent of the board limit", "percent"),
        (HistoryChannel.Power, _) => ("power draw", "watts"), _ => ("value", "unknown")
    };

    private static string GapReason(HistoryGapReason reason) => reason switch {
        HistoryGapReason.Sleep => "computer was asleep", HistoryGapReason.PowerOff => "computer was off", HistoryGapReason.NotRunning => "application was not running",
        HistoryGapReason.NotRecorded => "not recorded", HistoryGapReason.ClockChange => "clock was changed", HistoryGapReason.NoHistory => "nothing recorded before", _ => "unknown"
    };

    private static void HistorySeries(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        string? id = args.String("series", 64);
        int points = args.Int("maxPoints", 48, 1, 240);
        var (from, to) = args.Window(180);
        var info = data.HistoryInfo() ?? throw new McpToolException("There is no history on disk. Recording is turned off in NKS Task Manager or nothing has been recorded yet.");
        var o = new Obj(w).Begin();
        if (info.FirstMs > 0) { o.Time("storedFrom", info.FirstMs); o.Time("storedTo", info.LastMs); o.Int("storedDays", info.Days); }
        o.Time("from", from); o.Time("to", to);
        var series = data.HistorySeries(from, to);
        if (id is null) {
            var channels = new Dictionary<string, HashSet<HistoryChannel>>(StringComparer.Ordinal);
            foreach (var item in series) {
                if (!channels.TryGetValue(item.ResourceId, out var set)) channels[item.ResourceId] = set = [];
                set.Add(item.Channel);
            }
            var counters = new Dictionary<string, int>(StringComparer.Ordinal);
            var places = new Dictionary<string, int>(StringComparer.Ordinal);
            var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (resourceId, set) in channels) { string kind = KindOf(resourceId, set); kinds[resourceId] = kind; counters[kind] = counters.GetValueOrDefault(kind) + 1; }
            w.WriteStartArray("series");
            int written = 0;
            foreach (var item in series) {
                if (item.Channel == HistoryChannel.Processor) continue;
                if (++written > 150) { o.Bool("truncated", true); break; }
                string kind = kinds[item.ResourceId];
                if (!places.ContainsKey(item.ResourceId)) places[item.ResourceId] = PlaceOf(item.ResourceId, kind, channels, kinds);
                var (quantity, unit) = Meaning(item.Channel, kind);
                var row = new Obj(w).Begin();
                row.Literal("id", item.Id);
                row.Literal("device", counters[kind] > 1 ? kind + " " + places[item.ResourceId] : kind);
                row.Literal("quantity", quantity); row.Literal("unit", unit);
                if (item.Name.Length > 0) row.Str("label", item.Name);
                row.End();
            }
            w.WriteEndArray();
            o.End();
            return;
        }
        var chosen = Array.Find(series, item => item.Id == id) ?? throw new McpToolException("No series with this id in the range. List the series of the range first; ids change with the range.");
        var kindSet = new HashSet<HistoryChannel>();
        foreach (var item in series) if (item.ResourceId == chosen.ResourceId) kindSet.Add(item.Channel);
        var (what, unitName) = Meaning(chosen.Channel, KindOf(chosen.ResourceId, kindSet));
        var read = data.HistoryRead(id, from, to, points) ?? throw new McpToolException("The series cannot be read from the store.");
        o.Literal("id", id); o.Literal("quantity", what); o.Literal("unit", unitName);
        if (chosen.Name.Length > 0) o.Str("label", chosen.Name);
        long step = Math.Max(1, (to - from) / Math.Max(1, read.Buckets.Length));
        o.Num("stepSeconds", Math.Round(step / 1000.0, 1));
        double min = double.MaxValue, max = double.MinValue, sum = 0; int valid = 0;
        w.WriteStartArray("points");
        for (int i = 0; i < read.Buckets.Length; ++i) {
            var bucket = read.Buckets[i];
            var row = new Obj(w).Begin();
            row.Time("t", from + i * step);
            if (bucket.State == HistoryBucketState.Valid && double.IsFinite(bucket.Average)) {
                row.Num("average", bucket.Average); row.Num("minimum", bucket.Minimum); row.Num("maximum", bucket.Maximum);
                if (bucket.CoveragePermille < 1000) row.Num("coveragePercent", Math.Round(bucket.CoveragePermille / 10.0, 1));
                min = Math.Min(min, bucket.Minimum); max = Math.Max(max, bucket.Maximum); sum += bucket.Average; ++valid;
            } else row.Literal("missing", bucket.State == HistoryBucketState.NoData ? "no data recorded" : Obj.Reason(bucket.SampleState == SampleState.Valid ? SampleState.Unavailable : bucket.SampleState));
            row.End();
        }
        w.WriteEndArray();
        if (valid > 0) {
            var summary = new Obj(w).Begin("summary");
            summary.Num("average", Math.Round(sum / valid, 3)); summary.Num("minimum", min); summary.Num("maximum", max); summary.Num("pointsWithData", valid);
            summary.End();
        }
        w.WriteStartArray("gaps");
        foreach (var gap in read.Gaps) {
            var row = new Obj(w).Begin(); row.Time("from", gap.StartMs); row.Time("to", gap.EndMs); row.Literal("reason", GapReason(gap.Reason)); row.End();
        }
        w.WriteEndArray();
        if (read.GapsTruncated) o.Bool("gapsTruncated", true);
        o.End();
    }

    private static int PlaceOf(string resourceId, string kind, Dictionary<string, HashSet<HistoryChannel>> channels, Dictionary<string, string> kinds)
    {
        int place = 0;
        foreach (var other in channels.Keys.Order(StringComparer.Ordinal)) {
            if (kinds[other] != kind) continue;
            ++place;
            if (other == resourceId) return place;
        }
        return place;
    }

    private static ushort MetricId(string name) => name switch {
        "memory" => (ushort)HistoryProcessMetric.WorkingSetBytes, "privateMemory" => (ushort)HistoryProcessMetric.PrivateBytes,
        "readRate" => (ushort)HistoryProcessMetric.ReadBytesPerSecond, "writeRate" => (ushort)HistoryProcessMetric.WriteBytesPerSecond,
        "networkRate" => (ushort)HistoryProcessMetric.NetworkBytesPerSecond, "gpu" => (ushort)HistoryProcessMetric.GpuPercent, _ => (ushort)HistoryProcessMetric.CpuPercent
    };

    private static string MetricName(ushort id) => (HistoryProcessMetric)id switch {
        HistoryProcessMetric.CpuPercent => "cpuPercent", HistoryProcessMetric.WorkingSetBytes => "workingSetBytes", HistoryProcessMetric.PrivateBytes => "privateBytes",
        HistoryProcessMetric.ReadBytesPerSecond => "readBytesPerSecond", HistoryProcessMetric.WriteBytesPerSecond => "writeBytesPerSecond",
        HistoryProcessMetric.NetworkBytesPerSecond => "networkBytesPerSecond", HistoryProcessMetric.GpuPercent => "gpuPercent", _ => "metric" + id.ToString(CultureInfo.InvariantCulture)
    };

    private static void HistoryProcesses(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        string metric = args.Choice("metric", HistoryMetrics, "cpu");
        string order = args.Choice("order", ["total", "average", "maximum"], "average");
        int limit = args.Int("limit", 15, 1, 100);
        long? at = args.Instant("at");
        int tolerance = args.Int("toleranceSeconds", 30, 1, 3600);
        HistoryProcessResult? result;
        if (at is { } moment) {
            if (args.Has("from") || args.Has("to") || args.Has("lastMinutes")) throw new McpToolException("Give 'at' or a range, not both.");
            result = data.HistoryProcessesAt(moment, tolerance * 1000L);
        } else {
            var (from, to) = args.Window(60);
            result = data.HistoryTopProcesses(from, to, MetricId(metric), order == "total" ? HistoryProcessOrder.Total : order == "maximum" ? HistoryProcessOrder.Maximum : HistoryProcessOrder.Average, (uint)limit);
        }
        if (result is null) throw new McpToolException("The history on disk holds no processes for this time. Recording is turned off or the time is outside what was kept.");
        var o = new Obj(w).Begin();
        o.Time("from", result.StartMs); o.Time("to", result.EndMs); o.Num("frames", (ulong)result.Frames);
        if (result.Truncated) o.Bool("truncated", true);
        w.WriteStartArray("processes");
        int count = Math.Min(limit, result.Processes.Length);
        for (int i = 0; i < count; ++i) {
            var record = result.Processes[i];
            var row = new Obj(w).Begin();
            row.Int("pid", record.Identity.Pid); row.Str("name", record.Name);
            row.Num("presenceSeconds", Math.Round(record.PresenceMs / 1000.0, 1)); row.Num("samples", (ulong)record.Samples);
            for (int m = 0; m < result.Metrics.Length && m < record.Average.Length; ++m) {
                string name = MetricName(result.Metrics[m]);
                if ((record.ValidMask & (1u << m)) == 0) { row.Missing(name, "unavailable"); continue; }
                row.W.WriteStartObject(name);
                if (double.IsFinite(record.Average[m])) row.W.WriteNumber("average", record.Average[m]);
                if (double.IsFinite(record.Maximum[m])) row.W.WriteNumber("maximum", record.Maximum[m]);
                row.W.WriteEndObject();
            }
            row.End();
        }
        w.WriteEndArray();
        o.End();
    }

    // ---- application history ----

    private static void AppHistoryTool(ToolArgs args, IMcpData data, Utf8JsonWriter w)
    {
        int days = args.Int("days", 30, 1, 30);
        string sort = args.Choice("sort", ["cpu", "network", "metered"], "cpu");
        int limit = args.Int("limit", 25, 1, 200);
        var to = DateTime.UtcNow;
        var set = data.AppHistory(to.AddDays(-days), to);
        var rows = new List<AppUsageRow>(set.Rows);
        double Key(AppUsageRow row) => sort == "cpu" ? row.Cycles : sort == "network" ? (double)row.Sent + row.Received : row.Metered;
        rows.Sort((a, b) => Key(b).CompareTo(Key(a)));
        var o = new Obj(w).Begin();
        o.Literal("from", McpJson.Iso(new DateTimeOffset(set.FromUtc).ToUnixTimeMilliseconds())); o.Literal("to", McpJson.Iso(new DateTimeOffset(set.ToUtc).ToUnixTimeMilliseconds()));
        o.Num("applicationCount", rows.Count); o.Literal("sort", sort);
        w.WriteStartArray("applications");
        var row = new Obj(w);
        for (int i = 0; i < Math.Min(limit, rows.Count); ++i) {
            var usage = rows[i];
            row.Begin();
            string kind = usage.Kind switch { 0 => "program", 1 => "service", 2 => "package", _ => "other" };
            row.Literal("kind", kind);
            row.Str("name", usage.Kind == 0 ? McpPrivacy.FileName(usage.Identity) : usage.Identity);
            if (usage.Kind == 0) row.Str("path", usage.Identity);
            if (set.CyclesPerSecond is { } rate and > 0) row.Num("cpuSeconds", Math.Round(usage.Cycles / rate, 1)); else row.Missing("cpuSeconds", "unavailable");
            row.Num("sentBytes", usage.Sent); row.Num("receivedBytes", usage.Received); row.Num("meteredBytes", usage.Metered);
            row.End();
        }
        w.WriteEndArray();
        o.End();
    }
}
