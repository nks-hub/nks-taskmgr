using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NksTaskMgr.Native;

public enum HistoryStoreErrorKind : uint { None, Io, Untrusted, Unsupported, InvalidArgument, Busy }
public enum HistoryWriterState : uint { Off, Running, Failed, OtherProcess, Refused }
public enum HistoryBucketState : uint { Valid, NoData, Unavailable }
public enum HistoryGapReason : uint { Unknown, Sleep, PowerOff, NotRunning, NotRecorded, ClockChange, NoHistory }
[Flags] public enum HistoryGapFlags : uint { None = 0, ClockChanged = 1, Slept = 2 }
public enum HistoryProcessOrder : uint { Total, Average, Maximum }

/// <summary>Meanings of process metric numbers that every writer of the store agrees on.</summary>
public enum HistoryProcessMetric : ushort
{
    CpuPercent = 1, WorkingSetBytes = 2, PrivateBytes = 3, ReadBytesPerSecond = 4, WriteBytesPerSecond = 5, NetworkBytesPerSecond = 6, GpuPercent = 7
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryStoreError
{
    public HistoryStoreErrorKind Kind;
    public uint WindowsError;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct HistoryStoreConfig
{
    public uint Enabled, RetentionDays;
    public ulong RetentionBytes;
    public uint MergeAfterDays, ProcessMetricCount;
    public fixed ushort ProcessMetrics[NativeHistoryStore.MaximumProcessMetrics];
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryStoreStatus
{
    public HistoryWriterState State;
    public uint LastError;
    public long RetryInMs;
    public ulong FramesWritten, FramesDropped, ProcessesDropped, SeriesDropped, BytesWritten, Flushes;
    public uint QueuedFrames, DaysMerged, DaysDeleted, OtherWriterActive;
    public long LastWriteMs;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryStoreInfo
{
    public long FirstMs, LastMs;
    public ulong Bytes;
    public uint Days, FirstDay, LastDay, MergedDays, UnreadableDays, Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryDay
{
    public uint Day, FrameSeconds;
    public ulong Bytes;
    public uint Merged, Readable;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistorySeriesKeyData
{
    public HistoryChannel Channel;
    public uint Group, Index, Reserved;
    public String16 ResourceId, DetailId;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistorySeriesInfoData
{
    public HistoryChannel Channel;
    public uint Group, Index, Reserved;
    public String16 ResourceId, DetailId, Name;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct HistorySeriesView
{
    public HistorySeriesInfoData* Series;
    public uint Count, Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistorySeriesSampleData
{
    public HistoryChannel Channel;
    public uint Group, Index, Reserved;
    public String16 ResourceId, DetailId, Name;
    public Metric Metric;
}

/// <summary>Minimum is the lowest frame average in the bucket, Maximum the highest sample; all three hold only when State is Valid.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryBucket
{
    public double Minimum, Maximum, Average;
    public HistoryBucketState State;
    public SampleState SampleState;
    public uint CoveragePermille, Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct HistoryProcessSampleData
{
    public ulong BootLow, BootHigh;
    public uint Pid;
    public GenerationKind Kind;
    public ulong Generation;
    public String16 Name;
    public uint ValidMask, Reserved;
    public fixed double Values[NativeHistoryStore.MaximumProcessMetrics];
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct HistoryProcessEntryData
{
    public ulong BootLow, BootHigh;
    public uint Pid;
    public GenerationKind Kind;
    public ulong Generation;
    public String16 Name;
    public ulong PresenceMs;
    public uint Samples, ValidMask;
    public fixed double Average[NativeHistoryStore.MaximumProcessMetrics];
    public fixed double Maximum[NativeHistoryStore.MaximumProcessMetrics];
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct HistoryProcessView
{
    public long StartMs, EndMs;
    public uint Frames, Truncated;
    public ushort* Metrics;
    public uint MetricCount, ProcessCount;
    public HistoryProcessEntryData* Processes;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryGap
{
    public long StartMs, EndMs;
    public ulong SleptMs;
    public HistoryGapReason Reason;
    public HistoryGapFlags Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct HistoryDeleteResult
{
    public uint DeletedFiles, FailedFiles;
    public ulong DeletedBytes;
}

[InlineArray(NativeHistoryStore.MaximumProcessMetrics)]
public struct HistoryMetricValues
{
    private double first;
}

public readonly record struct HistorySeriesKey(HistoryChannel Channel, uint Group, uint Index, string ResourceId, string DetailId);
public sealed record HistorySeries(HistorySeriesKey Key, string Name);
public readonly record struct HistorySeriesSample(HistorySeriesKey Key, string Name, Metric Metric);
public readonly record struct HistoryProcessIdentity(BootIdentifier Boot, uint Pid, GenerationKind Kind, ulong Generation);

/// <summary>One process of a refresh. Bit i of ValidMask says that Values[i] holds the metric at position i of the configured set.</summary>
public struct HistoryProcessSample
{
    public HistoryProcessIdentity Identity;
    public string Name;
    public uint ValidMask;
    public HistoryMetricValues Values;
}

/// <summary>Average and Maximum are indexed like the Metrics of the result; bit i of ValidMask says whether position i holds a value.</summary>
public sealed record HistoryProcessRecord(HistoryProcessIdentity Identity, string Name, ulong PresenceMs, uint Samples, uint ValidMask,
    double[] Average, double[] Maximum);
public sealed record HistoryProcessResult(long StartMs, long EndMs, uint Frames, bool Truncated, ushort[] Metrics, HistoryProcessRecord[] Processes);

public sealed class NativeHistoryStoreException(NativeResult result, HistoryStoreError error)
    : Exception($"History store returned {result} ({error.Kind}, Windows error {error.WindowsError}).")
{
    public NativeResult Result { get; } = result;
    public HistoryStoreErrorKind Kind { get; } = error.Kind;
    public uint WindowsError { get; } = error.WindowsError;
}

/// <summary>
/// Persistent history on disk. One handle writes, any number read; every instant is UTC in milliseconds since 1970 and
/// a day is a number YYYYMMDD. Reading methods block on the disk and belong off the UI thread; the submit methods and
/// AttachTo do not touch the disk. See history_store_api.h for the contract of each call.
/// </summary>
public sealed class NativeHistoryStore : SafeHandleZeroOrMinusOneIsInvalid
{
    public const int MaximumProcessMetrics = 16, MaximumFrameProcesses = 128, MaximumBuckets = 65536, MaximumRankedProcesses = 4096,
        MaximumGaps = 4096, MaximumDays = 4096, MaximumSubmitted = 4096, MaximumSetSeries = 512, MaximumSetBuckets = 1 << 20;
    public const uint FrameMilliseconds = 5000, MergedFrameMilliseconds = 60000;
    public const uint DefaultRetentionDays = 30, DefaultMergeAfterDays = 7;
    public const ulong DefaultRetentionBytes = 2UL << 30;
    private const uint AbiVersion = 1, Create = 1;

    public NativeHistoryStore() : base(true) { }

    /// <summary>Opens the store in an absolute directory on a local drive. Opening neither writes nor records.</summary>
    public static NativeHistoryStore Open(string directory, bool create)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var result = HistoryStoreMethods.Open(AbiVersion, directory, checked((uint)directory.Length), create ? Create : 0, out var store);
        if (result == NativeResult.Ok) return store;
        var failure = Failure(result);
        store.Dispose();
        throw failure;
    }

    /// <summary>Applies the settings; with enabled the handle becomes the writer unless another one already is.</summary>
    public unsafe void Configure(bool enabled, uint retentionDays, ulong retentionBytes, uint mergeAfterDays, ReadOnlySpan<ushort> processMetrics)
    {
        if (processMetrics.Length > MaximumProcessMetrics) throw new ArgumentOutOfRangeException(nameof(processMetrics));
        HistoryStoreConfig config = new() {
            Enabled = enabled ? 1u : 0u, RetentionDays = retentionDays, RetentionBytes = retentionBytes, MergeAfterDays = mergeAfterDays,
            ProcessMetricCount = (uint)processMetrics.Length
        };
        for (int i = 0; i < processMetrics.Length; ++i) config.ProcessMetrics[i] = processMetrics[i];
        Check(HistoryStoreMethods.Configure(this, (uint)sizeof(HistoryStoreConfig), in config));
    }

    /// <summary>Feeds this store from the sampling threads of the monitor; it keeps recording until Detach or the end of the monitor.</summary>
    public void AttachTo(NativeMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        Check(HistoryStoreMethods.SetHistoryStore(monitor, this));
    }

    public static void Detach(NativeMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        Check(HistoryStoreMethods.ClearHistoryStore(monitor, 0));
    }

    /// <summary>Adds one sample of each process to the frame in progress; call once per refresh, also with nothing to submit.</summary>
    public unsafe void SubmitProcesses(ReadOnlySpan<HistoryProcessSample> samples, uint coveredMilliseconds = 0)
    {
        if (samples.Length > MaximumSubmitted) throw new ArgumentOutOfRangeException(nameof(samples));
        int units = 0;
        foreach (ref readonly var sample in samples) units = checked(units + (sample.Name?.Length ?? 0));
        var names = ArrayPool<char>.Shared.Rent(Math.Max(units, 1));
        var items = ArrayPool<HistoryProcessSampleData>.Shared.Rent(Math.Max(samples.Length, 1));
        try {
            fixed (char* text = names)
            fixed (HistoryProcessSampleData* native = items) {
                int offset = 0;
                for (int i = 0; i < samples.Length; ++i) {
                    ref readonly var sample = ref samples[i];
                    var name = sample.Name.AsSpan();
                    name.CopyTo(names.AsSpan(offset));
                    ref var item = ref native[i];
                    item = default;
                    item.BootLow = sample.Identity.Boot.Low; item.BootHigh = sample.Identity.Boot.High;
                    item.Pid = sample.Identity.Pid; item.Kind = sample.Identity.Kind; item.Generation = sample.Identity.Generation;
                    item.Name = new String16 { Data = text + offset, Length = (uint)name.Length };
                    item.ValidMask = sample.ValidMask;
                    for (int metric = 0; metric < MaximumProcessMetrics; ++metric) item.Values[metric] = sample.Values[metric];
                    offset += name.Length;
                }
                Check(HistoryStoreMethods.SubmitProcesses(this, (uint)sizeof(HistoryProcessSampleData), native, (uint)samples.Length, coveredMilliseconds));
            }
        } finally {
            ArrayPool<HistoryProcessSampleData>.Shared.Return(items);
            ArrayPool<char>.Shared.Return(names);
        }
    }

    /// <summary>Adds samples of series that the monitor does not produce.</summary>
    public unsafe void SubmitSeries(ReadOnlySpan<HistorySeriesSample> samples)
    {
        if (samples.Length > MaximumSubmitted) throw new ArgumentOutOfRangeException(nameof(samples));
        int units = 0;
        foreach (ref readonly var sample in samples)
            units = checked(units + (sample.Key.ResourceId?.Length ?? 0) + (sample.Key.DetailId?.Length ?? 0) + (sample.Name?.Length ?? 0));
        var texts = ArrayPool<char>.Shared.Rent(Math.Max(units, 1));
        var items = ArrayPool<HistorySeriesSampleData>.Shared.Rent(Math.Max(samples.Length, 1));
        try {
            fixed (char* text = texts)
            fixed (HistorySeriesSampleData* native = items) {
                var free = new Span<char>(text, texts.Length);
                for (int i = 0; i < samples.Length; ++i) {
                    ref readonly var sample = ref samples[i];
                    native[i] = new HistorySeriesSampleData {
                        Channel = sample.Key.Channel, Group = sample.Key.Group, Index = sample.Key.Index,
                        ResourceId = Place(sample.Key.ResourceId, ref free), DetailId = Place(sample.Key.DetailId, ref free),
                        Name = Place(sample.Name, ref free), Metric = sample.Metric
                    };
                }
                Check(HistoryStoreMethods.SubmitSeries(this, (uint)sizeof(HistorySeriesSampleData), native, (uint)samples.Length));
            }
        } finally {
            ArrayPool<HistorySeriesSampleData>.Shared.Return(items);
            ArrayPool<char>.Shared.Return(texts);
        }
    }

    /// <summary>Writes the frame in progress and flushes the file; false when the time ran out or the writer is not writing.</summary>
    public bool Flush(uint timeoutMilliseconds)
    {
        var result = HistoryStoreMethods.Flush(this, timeoutMilliseconds);
        if (result == NativeResult.NoData) return false;
        Check(result);
        return true;
    }

    public unsafe HistoryStoreStatus GetStatus()
    {
        Check(HistoryStoreMethods.GetStatus(this, (uint)sizeof(HistoryStoreStatus), out var status));
        return status;
    }

    public unsafe HistoryStoreInfo GetInfo()
    {
        Check(HistoryStoreMethods.GetInfo(this, (uint)sizeof(HistoryStoreInfo), out var info));
        return info;
    }

    /// <summary>Days of the store, oldest first.</summary>
    public unsafe HistoryDay[] ListDays()
    {
        Check(HistoryStoreMethods.ListDays(this, (uint)sizeof(HistoryDay), null, 0, out uint count));
        for (;;) {
            if (count == 0) return [];
            if (count > MaximumDays) throw new NativeMonitorException(NativeResult.AbiMismatch);
            var days = new HistoryDay[count];
            fixed (HistoryDay* target = days) Check(HistoryStoreMethods.ListDays(this, (uint)sizeof(HistoryDay), target, (uint)days.Length, out count));
            if (count <= days.Length) return count == days.Length ? days : days[..(int)count];
        }
    }

    /// <summary>Series recorded on the days that the range touches.</summary>
    public unsafe HistorySeries[] QuerySeries(long fromMs, long toMs)
    {
        Check(HistoryStoreMethods.QuerySeries(this, fromMs, toMs, out nint result));
        try {
            Check(HistoryStoreMethods.GetSeries(result, (uint)sizeof(HistorySeriesView), out var view));
            if (view.Count > 4096 || view.Count != 0 && view.Series is null) throw new NativeMonitorException(NativeResult.AbiMismatch);
            var series = new HistorySeries[view.Count];
            for (int i = 0; i < series.Length; ++i) {
                ref readonly var item = ref view.Series[i];
                series[i] = new(new(item.Channel, item.Group, item.Index, item.ResourceId.Copy(), item.DetailId.Copy()), item.Name.Copy());
            }
            return series;
        } finally { HistoryStoreMethods.Release(result); }
    }

    /// <summary>One series over [fromMs, toMs) reduced to buckets.Length equal buckets; time without frames gives NoData buckets.</summary>
    public unsafe void ReadSeries(in HistorySeriesKey key, long fromMs, long toMs, Span<HistoryBucket> buckets)
    {
        if (buckets.Length is 0 or > MaximumBuckets) throw new ArgumentOutOfRangeException(nameof(buckets));
        fixed (char* resource = key.ResourceId, detail = key.DetailId)
        fixed (HistoryBucket* target = buckets) {
            HistorySeriesKeyData native = new() {
                Channel = key.Channel, Group = key.Group, Index = key.Index,
                ResourceId = new String16 { Data = resource, Length = (uint)(key.ResourceId?.Length ?? 0) },
                DetailId = new String16 { Data = detail, Length = (uint)(key.DetailId?.Length ?? 0) }
            };
            Check(HistoryStoreMethods.ReadSeries(this, (uint)sizeof(HistorySeriesKeyData), in native, fromMs, toMs,
                (uint)sizeof(HistoryBucket), target, (uint)buckets.Length));
        }
    }

    /// <summary>
    /// Several series over [fromMs, toMs) in one pass over the files. Row i of <paramref name="buckets"/> belongs to keys[i]
    /// and all rows have the same length; a series that was not recorded gives a row of NoData.
    /// </summary>
    public unsafe void ReadSeriesSet(ReadOnlySpan<HistorySeriesKey> keys, long fromMs, long toMs, Span<HistoryBucket> buckets)
    {
        if (keys.Length is 0 or > MaximumSetSeries) throw new ArgumentOutOfRangeException(nameof(keys));
        if (buckets.Length is 0 or > MaximumSetBuckets || buckets.Length % keys.Length != 0 || buckets.Length / keys.Length > MaximumBuckets)
            throw new ArgumentOutOfRangeException(nameof(buckets));
        int units = 0;
        foreach (ref readonly var key in keys) units = checked(units + (key.ResourceId?.Length ?? 0) + (key.DetailId?.Length ?? 0));
        var texts = ArrayPool<char>.Shared.Rent(Math.Max(units, 1));
        var items = ArrayPool<HistorySeriesKeyData>.Shared.Rent(keys.Length);
        try {
            fixed (char* text = texts)
            fixed (HistorySeriesKeyData* native = items)
            fixed (HistoryBucket* target = buckets) {
                var free = new Span<char>(text, texts.Length);
                for (int i = 0; i < keys.Length; ++i) {
                    ref readonly var key = ref keys[i];
                    native[i] = new HistorySeriesKeyData {
                        Channel = key.Channel, Group = key.Group, Index = key.Index,
                        ResourceId = Place(key.ResourceId, ref free), DetailId = Place(key.DetailId, ref free)
                    };
                }
                Check(HistoryStoreMethods.ReadSeriesSet(this, (uint)sizeof(HistorySeriesKeyData), native, (uint)keys.Length, fromMs, toMs,
                    (uint)sizeof(HistoryBucket), target, (uint)(buckets.Length / keys.Length)));
            }
        } finally {
            ArrayPool<HistorySeriesKeyData>.Shared.Return(items);
            ArrayPool<char>.Shared.Return(texts);
        }
    }

    /// <summary>The processes of the newest frame at or before the instant, within the tolerance; null when there is none.</summary>
    public HistoryProcessResult? QueryProcessesAt(long atMs, long toleranceMs)
        => Processes(HistoryStoreMethods.QueryProcessesAt(this, atMs, toleranceMs, out nint result), result);

    /// <summary>The processes of the range ranked by one metric; null when no frame in the range has a process list.</summary>
    public HistoryProcessResult? QueryTopProcesses(long fromMs, long toMs, ushort metric, HistoryProcessOrder order, uint limit)
        => Processes(HistoryStoreMethods.QueryTopProcesses(this, fromMs, toMs, metric, (uint)order, limit, out nint result), result);

    /// <summary>Stretches of the range without frames that last at least minimumMs, oldest first.</summary>
    public unsafe HistoryGap[] ReadGaps(long fromMs, long toMs, long minimumMs, int capacity, out bool truncated)
    {
        if (capacity is <= 0 or > MaximumGaps) throw new ArgumentOutOfRangeException(nameof(capacity));
        var gaps = new HistoryGap[capacity];
        uint count, cut;
        fixed (HistoryGap* target = gaps)
            Check(HistoryStoreMethods.ReadGaps(this, fromMs, toMs, minimumMs, (uint)sizeof(HistoryGap), target, (uint)capacity, out count, out cut));
        if (count > capacity) throw new NativeMonitorException(NativeResult.AbiMismatch);
        truncated = cut != 0;
        return count == capacity ? gaps : gaps[..(int)count];
    }

    public unsafe HistoryDeleteResult DeleteAll()
    {
        Check(HistoryStoreMethods.DeleteAll(this, (uint)sizeof(HistoryDeleteResult), out var result));
        return result;
    }

    /// <summary>Deletes the days before the given day (YYYYMMDD).</summary>
    public unsafe HistoryDeleteResult DeleteBefore(uint day)
    {
        Check(HistoryStoreMethods.DeleteBefore(this, day, (uint)sizeof(HistoryDeleteResult), out var result));
        return result;
    }

    protected override bool ReleaseHandle() { HistoryStoreMethods.Close(handle); return true; }

    private static unsafe HistoryProcessResult? Processes(NativeResult status, nint result)
    {
        if (status == NativeResult.NoData) return null;
        Check(status);
        try {
            Check(HistoryStoreMethods.GetProcesses(result, (uint)sizeof(HistoryProcessView), out var view));
            if (view.MetricCount > MaximumProcessMetrics || view.ProcessCount > MaximumRankedProcesses
                || view.MetricCount != 0 && view.Metrics is null || view.ProcessCount != 0 && view.Processes is null)
                throw new NativeMonitorException(NativeResult.AbiMismatch);
            var metrics = new ReadOnlySpan<ushort>(view.Metrics, (int)view.MetricCount).ToArray();
            var processes = new HistoryProcessRecord[view.ProcessCount];
            for (int i = 0; i < processes.Length; ++i) {
                ref var item = ref view.Processes[i];
                var average = new double[metrics.Length];
                var maximum = new double[metrics.Length];
                for (int metric = 0; metric < metrics.Length; ++metric) { average[metric] = item.Average[metric]; maximum[metric] = item.Maximum[metric]; }
                processes[i] = new(new(new(item.BootLow, item.BootHigh), item.Pid, item.Kind, item.Generation), item.Name.Copy(),
                    item.PresenceMs, item.Samples, item.ValidMask, average, maximum);
            }
            return new(view.StartMs, view.EndMs, view.Frames, view.Truncated != 0, metrics, processes);
        } finally { HistoryStoreMethods.Release(result); }
    }

    // Copies a string to the start of the pinned buffer and moves the start behind it.
    private static unsafe String16 Place(string? value, ref Span<char> free)
    {
        var source = value.AsSpan();
        source.CopyTo(free);
        fixed (char* start = free) {
            String16 placed = new() { Data = start, Length = (uint)source.Length };
            free = free[source.Length..];
            return placed;
        }
    }

    // The cause is kept per thread by the native side, so it is read at once, before anything else can run here.
    private static unsafe NativeHistoryStoreException Failure(NativeResult result)
    {
        if (HistoryStoreMethods.LastError((uint)sizeof(HistoryStoreError), out var error) != NativeResult.Ok) error = default;
        return new(result, error);
    }

    private static void Check(NativeResult result)
    {
        if (result != NativeResult.Ok) throw Failure(result);
    }
}

internal static unsafe partial class HistoryStoreMethods
{
    private const string Library = "nks-monitor.dll";
    [LibraryImport(Library, EntryPoint = "nks_history_store_last_error")]
    internal static partial NativeResult LastError(uint dataSize, out HistoryStoreError error);
    [LibraryImport(Library, EntryPoint = "nks_history_store_open", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial NativeResult Open(uint abiVersion, string directory, uint length, uint flags, out NativeHistoryStore store);
    [LibraryImport(Library, EntryPoint = "nks_history_store_close")]
    internal static partial void Close(nint store);
    [LibraryImport(Library, EntryPoint = "nks_history_store_configure")]
    internal static partial NativeResult Configure(NativeHistoryStore store, uint dataSize, in HistoryStoreConfig config);
    [LibraryImport(Library, EntryPoint = "nks_monitor_set_history_store")]
    internal static partial NativeResult SetHistoryStore(NativeMonitor monitor, NativeHistoryStore store);
    [LibraryImport(Library, EntryPoint = "nks_monitor_set_history_store")]
    internal static partial NativeResult ClearHistoryStore(NativeMonitor monitor, nint store);
    [LibraryImport(Library, EntryPoint = "nks_history_store_submit_processes")]
    internal static partial NativeResult SubmitProcesses(NativeHistoryStore store, uint itemSize, HistoryProcessSampleData* items, uint count, uint coveredMilliseconds);
    [LibraryImport(Library, EntryPoint = "nks_history_store_submit_series")]
    internal static partial NativeResult SubmitSeries(NativeHistoryStore store, uint itemSize, HistorySeriesSampleData* items, uint count);
    [LibraryImport(Library, EntryPoint = "nks_history_store_flush")]
    internal static partial NativeResult Flush(NativeHistoryStore store, uint timeoutMs);
    [LibraryImport(Library, EntryPoint = "nks_history_store_get_status")]
    internal static partial NativeResult GetStatus(NativeHistoryStore store, uint dataSize, out HistoryStoreStatus status);
    [LibraryImport(Library, EntryPoint = "nks_history_store_get_info")]
    internal static partial NativeResult GetInfo(NativeHistoryStore store, uint dataSize, out HistoryStoreInfo info);
    [LibraryImport(Library, EntryPoint = "nks_history_store_list_days")]
    internal static partial NativeResult ListDays(NativeHistoryStore store, uint itemSize, HistoryDay* items, uint capacity, out uint count);
    [LibraryImport(Library, EntryPoint = "nks_history_store_query_series")]
    internal static partial NativeResult QuerySeries(NativeHistoryStore store, long fromMs, long toMs, out nint result);
    [LibraryImport(Library, EntryPoint = "nks_history_store_read_series")]
    internal static partial NativeResult ReadSeries(NativeHistoryStore store, uint keySize, in HistorySeriesKeyData key, long fromMs, long toMs,
        uint bucketSize, HistoryBucket* buckets, uint bucketCount);
    [LibraryImport(Library, EntryPoint = "nks_history_store_read_series_set")]
    internal static partial NativeResult ReadSeriesSet(NativeHistoryStore store, uint keySize, HistorySeriesKeyData* keys, uint keyCount, long fromMs, long toMs,
        uint bucketSize, HistoryBucket* buckets, uint bucketCount);
    [LibraryImport(Library, EntryPoint = "nks_history_store_query_processes_at")]
    internal static partial NativeResult QueryProcessesAt(NativeHistoryStore store, long atMs, long toleranceMs, out nint result);
    [LibraryImport(Library, EntryPoint = "nks_history_store_query_top_processes")]
    internal static partial NativeResult QueryTopProcesses(NativeHistoryStore store, long fromMs, long toMs, uint metric, uint order, uint limit, out nint result);
    [LibraryImport(Library, EntryPoint = "nks_history_store_result_get_series")]
    internal static partial NativeResult GetSeries(nint result, uint dataSize, out HistorySeriesView view);
    [LibraryImport(Library, EntryPoint = "nks_history_store_result_get_processes")]
    internal static partial NativeResult GetProcesses(nint result, uint dataSize, out HistoryProcessView view);
    [LibraryImport(Library, EntryPoint = "nks_history_store_result_release")]
    internal static partial void Release(nint result);
    [LibraryImport(Library, EntryPoint = "nks_history_store_read_gaps")]
    internal static partial NativeResult ReadGaps(NativeHistoryStore store, long fromMs, long toMs, long minimumMs, uint itemSize, HistoryGap* items,
        uint capacity, out uint count, out uint truncated);
    [LibraryImport(Library, EntryPoint = "nks_history_store_delete_all")]
    internal static partial NativeResult DeleteAll(NativeHistoryStore store, uint dataSize, out HistoryDeleteResult result);
    [LibraryImport(Library, EntryPoint = "nks_history_store_delete_before")]
    internal static partial NativeResult DeleteBefore(NativeHistoryStore store, uint day, uint dataSize, out HistoryDeleteResult result);
}
