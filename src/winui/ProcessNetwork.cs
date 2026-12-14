using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Network bytes of one process generation. With the ETW capture: the last complete 1 s window split by direction and
/// the sum since capture start. Without it (<paramref name="Split"/> false): both directions in SentPerSecond and the
/// lifetime sum of the process, as the kernel's energy accounting does not separate them.
/// </summary>
internal readonly record struct ProcessNetworkRate(double SentPerSecond, double ReceivedPerSecond, ulong TotalBytes, bool Split = true)
{
    internal double PerSecond => SentPerSecond + ReceivedPerSecond;
    /// <summary>Bytes per second in megabits like the native Task Manager.</summary>
    internal static string Text(double bytesPerSecond) => Display.Number(bytesPerSecond / 125000, " Mb/s");
    internal string Detail(string bound) => Split
        ? Loc.F("Síť: příjem {0} · odeslání {1}", bound + Text(ReceivedPerSecond), bound + Text(SentPerSecond))
        : Loc.F("Síť: {0} (příjem a odeslání dohromady)", bound + Text(PerSecond));
    internal string TotalText => (Split ? Loc.T("Síť od spuštění záznamu:") : Loc.T("Síť od spuštění procesu:")) + " ";
}

/// <summary>Where the per-process network rates on screen come from, in the order they are preferred.</summary>
internal enum ProcessNetworkSource { Capture, Snapshot, Handles }

/// <summary>Where the per-process read and write rates on screen come from, in the order they are preferred.</summary>
internal enum ProcessDiskSource { Snapshot, IoCounters }

/// <summary>
/// Network bytes per process from the kernel's energy accounting (NtQueryInformationProcess ProcessEnergyValues,
/// NetworkTxRxBytes), readable with PROCESS_QUERY_LIMITED_INFORMATION by a standard user. The native Task Manager shows
/// the same counter through SRUM; received and sent bytes are one sum. Handles stay open between snapshots.
/// Used only where the system snapshot does not list the counter for every process (before Windows 11 24H2).
/// </summary>
internal static partial class ProcessEnergyNetwork
{
    private const int ProcessEnergyValues = 76, NetworkTxRxBytes = 88, ProcessSequenceNumber = 92;
    private static readonly Dictionary<ProcessKey, Counter> counters = [];
    private static readonly byte[] buffer = new byte[512];
    private static Dictionary<ProcessKey, ProcessNetworkRate>? lastRates;
    private static long lastRatesAt;

    private sealed class Counter(nint handle) { internal readonly nint Handle = handle; internal ulong Bytes; internal long Timestamp; }

    /// <summary>Rates since the previous call for the given generations; a generation seen for the first time or unreadable has none.</summary>
    internal static Dictionary<ProcessKey, ProcessNetworkRate> Rates(IEnumerable<ProcessKey> keys)
    {
        // The counters advance about once a second; querying every handle on faster ticks only yields noisy rates.
        long started = Stopwatch.GetTimestamp();
        if (lastRates is not null && started - lastRatesAt < Stopwatch.Frequency * 9 / 10) return lastRates;
        var rates = new Dictionary<ProcessKey, ProcessNetworkRate>();
        var seen = new HashSet<ProcessKey>();
        foreach (var key in keys) {
            if (key.Kind is not (GenerationKind.CreationTime or GenerationKind.SequenceNumber) || key.Pid == 0 || !seen.Add(key)) continue;
            bool known = counters.TryGetValue(key, out var counter);
            if (!known && (counter = Open(key)) is null) continue;
            long now = Stopwatch.GetTimestamp();
            if (NtQueryInformationProcess(counter!.Handle, ProcessEnergyValues, buffer, buffer.Length, out int returned) < 0 || returned < NetworkTxRxBytes + 8) continue;
            ulong bytes = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(NetworkTxRxBytes));
            if (known && bytes >= counter.Bytes && now > counter.Timestamp)
                rates[key] = new((bytes - counter.Bytes) * (double)Stopwatch.Frequency / (now - counter.Timestamp), 0, bytes, Split: false);
            counter.Bytes = bytes; counter.Timestamp = now;
            counters[key] = counter;
        }
        foreach (var key in counters.Keys.Where(key => !seen.Contains(key)).ToArray()) { CloseHandle(counters[key].Handle); counters.Remove(key); }
        lastRates = rates; lastRatesAt = started;
        return rates;
    }

    /// <summary>Closes every handle, for example when the ETW capture takes over.</summary>
    internal static void Clear()
    {
        foreach (var counter in counters.Values) CloseHandle(counter.Handle);
        counters.Clear();
        lastRates = null;
    }

    private static Counter? Open(ProcessKey key)
    {
        nint process = OpenProcess(0x1000, false, key.Pid);
        if (process == 0) return null;
        // A reused PID must not inherit the counter of an earlier process.
        if ((key.Kind == GenerationKind.SequenceNumber ? SequenceNumber(process) : GetProcessTimes(process, out long created, out _, out _, out _) ? (ulong)created : 0) == key.Generation)
            return new Counter(process);
        CloseHandle(process);
        return null;
    }

    /// <summary>The process sequence number that newer Windows builds use as the process generation; 0 when unavailable.</summary>
    internal static ulong SequenceNumber(nint process)
    {
        var value = new byte[8];
        return NtQueryInformationProcess(process, ProcessSequenceNumber, value, value.Length, out int returned) >= 0 && returned == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(value) : 0;
    }

    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
    [LibraryImport("ntdll.dll")] private static partial int NtQueryInformationProcess(nint process, int informationClass, byte[] information, int length, out int returned);
}

/// <summary>Network rates per process generation from the application-wide ETW capture in ProcessCapture (needs an elevated token).</summary>
/// <remarks>Only Direct samples count. Unknown bytes in the shown window make every value a lower bound.
/// Samples upsert by epoch and sample id, so a revoked sample leaves the sums.</remarks>
internal static class ProcessNetwork
{
    /// <summary>The sources the rows of the main window show now; <see cref="Help"/> and <see cref="IoHelp"/> name them.</summary>
    internal static ProcessNetworkSource Source { get; private set; } = ProcessNetworkSource.Handles;
    internal static ProcessDiskSource DiskSource { get; private set; } = ProcessDiskSource.IoCounters;
    /// <summary>Raised on the UI thread when a source changed, for tooltips that were written ahead.</summary>
    internal static event Action? SourcesChanged;

    internal static void SetSources(ProcessNetworkSource network, ProcessDiskSource disk)
    {
        if (Source == network && DiskSource == disk) return;
        Source = network; DiskSource = disk; SourcesChanged?.Invoke();
    }

    /// <summary>The ETW capture once it has a complete window, else the system snapshot where it lists the counters, else one handle per process.</summary>
    internal static ProcessNetworkSource Choose(bool capture, bool snapshot) =>
        capture ? ProcessNetworkSource.Capture : snapshot ? ProcessNetworkSource.Snapshot : ProcessNetworkSource.Handles;

    /// <summary>
    /// Network rate of a process from its entry in the system snapshot: both directions in one sum and the bytes since the process started.
    /// Null without the entry, before its first rate window closed and after a counter that went backwards.
    /// </summary>
    internal static ProcessNetworkRate? SnapshotRate(in ProcessExtensionInfo entry) =>
        entry.State == SampleState.Valid && entry.NetworkBytesPerSecond.State == SampleState.Valid
            ? new(entry.NetworkBytesPerSecond.Value, 0, entry.NetworkBytes, Split: false) : null;

    /// <summary>
    /// The read and write rates a process row shows: the storage bytes of its snapshot entry when it has one, else its I/O counters,
    /// which also count pipes and files served from the cache.
    /// </summary>
    internal static (Metric Read, Metric Write) ShownIo(in ProcessInfo process, in ProcessExtensionInfo entry) => entry.State == SampleState.Valid
        ? (entry.DiskReadBytesPerSecond, entry.DiskWriteBytesPerSecond) : (process.ReadIoBytesPerSecond, process.WriteIoBytesPerSecond);

    /// <summary>Column and caption help shared by every place that shows per-process network traffic; it names the source in use.</summary>
    internal static string Help => HelpOf(Source);
    /// <summary>What the read and write values of a process count, so I/O counters are not read as disk activity; it names the source in use.</summary>
    internal static string IoHelp => IoHelpOf(DiskSource);

    internal static string HelpOf(ProcessNetworkSource source)
    {
        string split = Loc.T("Příjem a odeslání zvlášť měří Windows jen pro aplikaci spuštěnou jako správce.");
        return Loc.T("Síťový provoz podle procesu.") + " " + source switch {
            ProcessNetworkSource.Capture => Loc.T("Zdroj: záznam síťových událostí Windows (ETW), příjem a odeslání TCP/UDP zvlášť. Hodnota je za uzavřenou sekundu asi před 5 s a ≥ znamená, že část provozu nešlo přiřadit."),
            ProcessNetworkSource.Snapshot => Loc.T("Zdroj: seznam procesů Windows, příjem a odeslání dohromady, i u systémových procesů.") + " " + split,
            _ => Loc.T("Zdroj: čítače čtené z každého procesu zvlášť, příjem a odeslání dohromady. U procesů, které Windows běžnému uživateli neotevře, je „—“.") + " " + split
        };
    }

    internal static string IoHelpOf(ProcessDiskSource source) => source == ProcessDiskSource.Snapshot
        ? Loc.T("Zdroj: seznam procesů Windows, jen čtení z disků a zápis do souborů na discích. Roury, sokety a čtení z mezipaměti se nepočítají.")
        : Loc.T("Zdroj: čítače I/O procesu.") + " " + Loc.T("Čtení a zápis souborů, rour a zařízení dohromady, včetně souborů z mezipaměti; není to jen disk. Síť ukazuje zvlášť sloupec Síť.");

    /// <summary>Help of the per-disk process list, which only the ETW capture can fill.</summary>
    internal static string DiskCaptureHelp => Loc.T("Zdroj: záznam diskových událostí Windows (ETW).") + " "
        + Loc.T("Bajty, které proces četl a zapisoval na tento fyzický disk, za uzavřenou sekundu asi před 5 s. Zápisy z mezipaměti provádí Windows později a často pod procesem System.");

    /// <summary>Checks the source order on invented values, then that the rows of the running window show what the tooltips name.</summary>
    internal static void Check(MonitorModel model)
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        CheckValues();
        const int switches = ProcessColumns.ContextSwitches;
        var own = model.Processes.Single(row => row.Key.Pid == Environment.ProcessId);
        bool listed = own.Extension.State == SampleState.Valid;
        Require(Source == model.NetworkSource && DiskSource == model.DiskSource, "The tooltips name other sources than the rows show.");
        Require(listed == (model.DiskSource == ProcessDiskSource.Snapshot) && listed == (own.ReadIo.Source == MetricSource.ProcessExtension)
            && listed == (own.WriteIo.Source == MetricSource.ProcessExtension), "The read and write rates of the own process do not come from the source in use.");
        Require(!listed || model.NetworkSource != ProcessNetworkSource.Handles, "Process handles were read for the network although the system snapshot lists it.");
        // The checks before this one can take long enough for the sample to count as stale, and the cell then says so.
        Require(listed ? own.Extension.ContextSwitches > 0 : (own.Stale || own.ExtraText(switches) == "—") && own.ExtraSortValue(switches) < 0,
            "The context switches of the own process do not follow its snapshot entry.");
    }

    private static void CheckValues()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Choose(true, true) == ProcessNetworkSource.Capture && Choose(true, false) == ProcessNetworkSource.Capture
            && Choose(false, true) == ProcessNetworkSource.Snapshot && Choose(false, false) == ProcessNetworkSource.Handles,
            "The network sources are not tried in the order capture, snapshot, handles.");
        var missing = ProcessExtensionInfo.Missing;
        Require(missing.State == SampleState.Unavailable && missing.DiskReadBytesPerSecond.State == SampleState.Unavailable
            && missing.DiskWriteBytesPerSecond.State == SampleState.Unavailable && missing.NetworkBytesPerSecond.State == SampleState.Unavailable
            && missing.ContextSwitchesPerSecond.State == SampleState.Unavailable, "A process without a snapshot entry reads as measured.");
        static Metric Rate(double value, SampleState state = SampleState.Valid) => new() { Value = value, State = state, Source = MetricSource.ProcessExtension };
        var entry = new ProcessExtensionInfo {
            State = SampleState.Valid, NetworkBytes = 5000, NetworkBytesPerSecond = Rate(1250), DiskReadBytesPerSecond = Rate(2048), DiskWriteBytesPerSecond = Rate(4096)
        };
        Require(SnapshotRate(missing) is null && SnapshotRate(entry) is { Split: false, PerSecond: 1250, ReceivedPerSecond: 0, TotalBytes: 5000 },
            "The snapshot network rate of a process was not taken from its entry.");
        foreach (var state in new[] { SampleState.First, SampleState.Gap, SampleState.Unavailable }) {
            var waiting = entry; waiting.NetworkBytesPerSecond = Rate(1250, state);
            Require(SnapshotRate(waiting) is null, "A snapshot network rate without a closed window was shown: " + state);
        }
        var idle = entry; idle.NetworkBytesPerSecond = Rate(0);
        Require(SnapshotRate(idle) is { PerSecond: 0, TotalBytes: 5000 }, "An idle process lost its measured network rate of zero.");
        var process = new ProcessInfo { ReadIoBytesPerSecond = new Metric { Value = 7, State = SampleState.Valid }, WriteIoBytesPerSecond = new Metric { Value = 9, State = SampleState.Valid } };
        var storage = ShownIo(process, entry); var counters = ShownIo(process, missing);
        Require(storage.Read.Value == 2048 && storage.Write.Value == 4096 && storage.Read.Source == MetricSource.ProcessExtension && storage.Write.Source == MetricSource.ProcessExtension
            && counters.Read.Value == 7 && counters.Write.Value == 9 && counters.Read.Source == MetricSource.NativeProcess,
            "The read and write rates did not prefer the storage bytes of the snapshot entry over the I/O counters.");
        var first = entry; first.DiskReadBytesPerSecond = Rate(0, SampleState.First); first.DiskWriteBytesPerSecond = Rate(0, SampleState.Gap);
        var pending = ShownIo(process, first);
        Require(pending.Read.State == SampleState.First && pending.Write.State == SampleState.Gap, "A storage rate that is not measured yet fell back to another counter.");
        var row = new ProcessRow(new ProcessKey(new(1, 2), 42, GenerationKind.SequenceNumber, 7));
        Require(row.Extension.State == SampleState.Unavailable && row.NetworkRate is null, "A new process row reads as measured by the snapshot.");
        const int switches = ProcessColumns.ContextSwitches;
        int notified = 0; row.PropertyChanged += (_, args) => { if (args.PropertyName == ProcessRow.ExtraColumnsProperty) ++notified; };
        Require(!row.SetExtension(missing) && row.ContextSwitchRate is null && row.ExtraText(switches) == "—" && row.ExtraSortValue(switches) < 0,
            "A process without a snapshot entry shows a context switch rate.");
        var switching = entry; switching.ContextSwitchesPerSecond = Rate(1234.4);
        Require(row.SetExtension(switching) && !row.SetExtension(switching) && row.ExtraText(switches) == 1234.ToString("N0", Loc.Culture)
            && row.ExtraSortValue(switches) == 1234.4 && !QuietValue.Is(row.ExtraText(switches)), "A measured context switch rate was not shown or sorted.");
        foreach (var state in new[] { SampleState.First, SampleState.Gap }) {
            var waiting = switching; waiting.ContextSwitchesPerSecond = Rate(1234.4, state);
            Require(row.SetExtension(waiting) && row.ExtraText(switches) == "—" && row.ExtraSortValue(switches) < 0,
                "A context switch rate without two snapshots of one process was shown: " + state);
        }
        var resting = switching; resting.ContextSwitchesPerSecond = Rate(0);
        Require(row.SetExtension(resting) && row.ExtraText(switches) == 0.ToString("N0", Loc.Culture) && row.ExtraSortValue(switches) == 0 && QuietValue.Is(row.ExtraText(switches)),
            "An idle process does not show a measured context switch rate of zero.");
        row.NotifyExtraColumns();
        Require(notified == 1 && row.SetExtension(missing) && row.ExtraText(switches) == "—", "The context switch column was not refreshed, or kept a value after its entry was gone.");
        Require(ProcessEnergy.Help(switches) != ProcessEnergy.Help(35) && ProcessEnergy.Help(switches) != ProcessEnergy.Help(36),
            "The context switch column shows the help of an energy column.");
        var helps = new[] { ProcessNetworkSource.Capture, ProcessNetworkSource.Snapshot, ProcessNetworkSource.Handles }.Select(HelpOf).ToArray();
        Require(helps.Distinct().Count() == 3 && helps.All(text => text.StartsWith(Loc.T("Síťový provoz podle procesu."), StringComparison.Ordinal))
            && IoHelpOf(ProcessDiskSource.Snapshot) != IoHelpOf(ProcessDiskSource.IoCounters) && Help == HelpOf(Source) && IoHelp == IoHelpOf(DiskSource)
            && MeasurementText.Source(MetricSource.ProcessExtension) != MeasurementText.Source((MetricSource)uint.MaxValue),
            "The help of a network or disk value does not name its source.");
        // The sources are restored, so the tooltips of the running window stay true.
        var (network, disk) = (Source, DiskSource);
        int raised = 0; void Count() => ++raised;
        SourcesChanged += Count;
        try {
            var other = network == ProcessNetworkSource.Snapshot ? ProcessNetworkSource.Handles : ProcessNetworkSource.Snapshot;
            SetSources(other, disk); SetSources(other, disk);
            Require(raised == 1 && Source == other && Help == HelpOf(other), "A changed network source was not announced exactly once.");
        } finally { SourcesChanged -= Count; SetSources(network, disk); }
    }

    internal const int MaximumSamples = 8192;
    // Native drains 2 s after delivery and ETW flushes every 1 s; older windows no longer receive bytes.
    private const long CompleteAfterWindows = 5;
    private static readonly Dictionary<(ulong Epoch, ulong Id), ProcessTrafficSample> samples = [];
    private static readonly Queue<(ulong Epoch, ulong Id)> order = new();
    // Disk samples of the same capture, kept apart so a busy disk never evicts network samples.
    private static readonly Dictionary<(ulong Epoch, ulong Id), ProcessTrafficSample> diskSamples = [];
    private static readonly Queue<(ulong Epoch, ulong Id)> diskOrder = new();
    private static BootIdentifier boot;
    private static long frequency, coveredFrom;
    private static bool running, trimmed;

    internal static void Observe(ProcessEventBatchInfo info, ProcessTrafficBatch? batch)
    {
        if (batch is null || info.State != ProcessEventMonitorState.Running || info.BootState != SampleState.Valid
            || info.QpcFrequency != Stopwatch.Frequency || batch.Info.NetworkState is not (SampleState.First or SampleState.Gap or SampleState.Valid)
            || batch.Info.IdentityProviderState is not (SampleState.First or SampleState.Valid)) { Clear(); return; }
        if (!running || info.Boot != boot) {
            Clear(); running = true; boot = info.Boot; frequency = info.QpcFrequency;
            coveredFrom = Stopwatch.GetTimestamp() + frequency;
        }
        foreach (var sample in batch.Samples) {
            bool disk = sample.Source == ProcessTrafficSource.PhysicalDisk;
            var key = (sample.AttributionEpoch, sample.SampleId);
            var store = disk ? diskSamples : samples;
            if (!store.ContainsKey(key)) (disk ? diskOrder : order).Enqueue(key);
            store[key] = sample;
        }
        while (samples.Count > MaximumSamples) { samples.Remove(order.Dequeue()); trimmed = true; }
        while (diskSamples.Count > MaximumSamples) diskSamples.Remove(diskOrder.Dequeue());
    }

    internal static void Clear() { samples.Clear(); order.Clear(); diskSamples.Clear(); diskOrder.Clear(); running = trimmed = false; }

    /// <summary>
    /// Bytes each process generation read and wrote on one physical disk in the newest complete window; null while the
    /// capture has no complete window. Only completions whose issuing thread names the process count.
    /// </summary>
    internal static Dictionary<ProcessKey, (double Read, double Write)>? DiskRates(uint disk, long? nowQpc = null)
    {
        if (!running) return null;
        long window = ((nowQpc ?? Stopwatch.GetTimestamp()) / frequency - CompleteAfterWindows) * frequency;
        if (window < coveredFrom) return null;
        var rates = new Dictionary<ProcessKey, (double Read, double Write)>();
        foreach (var sample in diskSamples.Values) {
            if (sample.Device != disk || sample.StartQpc != window || sample.Attribution != ProcessTrafficAttribution.IssuingThreadOwner
                || sample.IdentityKind != GenerationKind.CreationTime) continue;
            var key = new ProcessKey(boot, sample.Pid, GenerationKind.CreationTime, sample.Generation);
            rates.TryGetValue(key, out var rate);
            rates[key] = sample.Direction == ProcessTrafficDirection.Read ? (rate.Read + sample.ObservedBytes, rate.Write) : (rate.Read, rate.Write + sample.ObservedBytes);
        }
        return rates;
    }

    /// <summary>Rates of the newest complete window; null while there is no complete window of a running capture.</summary>
    internal static Dictionary<ProcessKey, ProcessNetworkRate>? Rates(out bool partial, out bool totalPartial, long? nowQpc = null)
    {
        partial = totalPartial = trimmed;
        if (!running) return null;
        long window = ((nowQpc ?? Stopwatch.GetTimestamp()) / frequency - CompleteAfterWindows) * frequency;
        if (window < coveredFrom) return null;
        var rates = new Dictionary<ProcessKey, ProcessNetworkRate>();
        foreach (var sample in samples.Values) {
            if (sample.Attribution != ProcessTrafficAttribution.Direct || sample.IdentityKind != GenerationKind.CreationTime) {
                totalPartial = true; partial |= sample.StartQpc == window; continue;
            }
            var key = new ProcessKey(boot, sample.Pid, GenerationKind.CreationTime, sample.Generation);
            rates.TryGetValue(key, out var rate);
            double bytes = sample.StartQpc == window ? sample.ObservedBytes : 0;
            rates[key] = new(rate.SentPerSecond + (sample.Direction == ProcessTrafficDirection.Sent ? bytes : 0),
                rate.ReceivedPerSecond + (sample.Direction == ProcessTrafficDirection.Received ? bytes : 0),
                ulong.MaxValue - rate.TotalBytes < sample.ObservedBytes ? ulong.MaxValue : rate.TotalBytes + sample.ObservedBytes);
        }
        return rates;
    }
}
