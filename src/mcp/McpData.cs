using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>A source of data could not answer; the text says why and is shown to the client as it is.</summary>
internal sealed class McpDataException(string message) : Exception(message);

/// <summary>One process of the newest process sample. The identity of the account, the command line and the window are never part of it.</summary>
internal sealed record ProcessRow(uint Pid, uint ParentPid, string Name, uint Threads, uint Handles, uint Flags, ulong WorkingSetBytes, ulong PrivateBytes,
    ulong Kernel100ns, ulong User100ns, Metric Cpu, Metric ReadRate, Metric WriteRate, ProcessExtraInfo? Extra, ProcessExtensionInfo? Extension);

/// <summary>The newest process sample. <see cref="Cpu"/> and <see cref="Memory"/> describe the whole machine.</summary>
internal sealed record ProcessSet(long MeasuredAtUnixNs, long AgeMs, uint LogicalProcessors, string CpuModel, Metric Cpu, MemoryInfo Memory,
    ProcessMeasurements? Measurements, ushort[] ProcessorEfficiency, Metric CpuPower, ProcessRow[] Rows, string? Error);

/// <summary>Up to three values of a device with their measurement description, when the library gave one.</summary>
internal sealed record ResourceRow(ResourceKind Kind, string Id, string Title, string Description, string Status, double Capacity,
    Metric Primary, Metric Secondary, Metric Tertiary, MeasurementMetadata? PrimaryMeta, MeasurementMetadata? SecondaryMeta, MeasurementMetadata? TertiaryMeta,
    MeasurementMetadata? CapacityMeta);

internal sealed record GpuEngineRow(string Id, string Name, Metric Utilization);
internal sealed record GpuRow(string ResourceId, double SharedCapacity, Metric Temperature, GpuEngineRow[] Engines, GpuSensorInfo? Sensors);
internal sealed record BatteryRow(string ResourceId, BatteryState State, BatteryFlags Flags, Metric RemainingSeconds, Metric WearPercent, Metric CycleCount,
    Metric FullChargeWattHours, Metric DesignWattHours);
internal sealed record FactRow(string ResourceId, string Name, string Value);

/// <summary>The newest resource sample: disks, adapters, GPUs, batteries and the facts the system reports about them.</summary>
internal sealed record ResourceSet(long MeasuredAtUnixNs, long AgeMs, ResourceRow[] Resources, GpuRow[] Gpus, BatteryRow[] Batteries,
    FactRow[] Facts, ResourceFlags Flags, string? Error);

internal sealed record ServiceRow(string Name, string DisplayName, uint State, uint Pid, uint Type, uint ConfigError, uint StartType, bool Delayed,
    string Account, string Group, string Command, string[] Dependencies);

internal sealed record StartupRow(StartupSource Source, StartupState State, ulong ChangedFileTime, string Name, string Command, string Location, string Target);

internal sealed record AppUsageRow(string Identity, int Kind, ulong Cycles, ulong Sent, ulong Received, ulong Metered);
internal sealed record AppUsageSet(DateTime FromUtc, DateTime ToUtc, double? CyclesPerSecond, AppUsageRow[] Rows);

internal sealed record SeriesRow(string Id, HistoryChannel Channel, string ResourceId, string Name);
internal sealed record BucketRow(HistoryBucketState State, SampleState SampleState, double Minimum, double Maximum, double Average, uint CoveragePermille);
internal sealed record GapRow(long StartMs, long EndMs, HistoryGapReason Reason);
internal sealed record SeriesData(BucketRow[] Buckets, GapRow[] Gaps, bool GapsTruncated);
internal sealed record HistoryInfoRow(long FirstMs, long LastMs, uint Days, HistoryWriterState? Writer);

/// <summary>Everything a tool may read. The live implementation reads the monitor, the history store and the system; a self-test supplies invented values.</summary>
internal interface IMcpData : IDisposable
{
    ProcessSet Processes();
    ResourceSet Resources();
    ServiceRow[] Services();
    StartupRow[] Startup();
    HistoryInfoRow? HistoryInfo();
    SeriesRow[] HistorySeries(long fromMs, long toMs);
    SeriesData? HistoryRead(string seriesId, long fromMs, long toMs, int buckets);
    HistoryProcessResult? HistoryProcessesAt(long atMs, long toleranceMs);
    HistoryProcessResult? HistoryTopProcesses(long fromMs, long toMs, ushort metric, HistoryProcessOrder order, uint limit);
    AppUsageSet AppHistory(DateTime fromUtc, DateTime toUtc);
    /// <summary>Stops sampling and closes what is open; the next read starts again.</summary>
    void Release();
    /// <summary>Releases the sources when nothing was read for the given time.</summary>
    void ReleaseIfIdle(long idleMilliseconds);
}
