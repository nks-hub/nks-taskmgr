using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

/// <summary>
/// GPU use per process from the "GPU Engine" performance counters, like the GPU column of Task Manager: the busiest engine of each
/// process. The counters are read on a timer thread because one read can take tens of milliseconds with many GPU processes.
/// </summary>
internal static partial class ProcessGpu
{
    private const uint FormatDouble = 0x200, NoCap100 = 0x8000, MoreData = 0x800007D2, NoData = 0x800007D5;
    private static readonly Lock gate = new();
    private static Reading? latest;

    /// <summary>Busiest engine per PID, and each process's use of every engine for totals over several processes.</summary>
    internal sealed record Reading(Dictionary<uint, double> ByProcess, Dictionary<uint, Dictionary<string, double>> Engines);
    private static Timer? timer;
    private static uint period;
    private static nint query, counter;
    private static bool unavailable, primed;
    private static int reading;

    /// <summary>Utilization by PID from the newest read; null while not measured or when Windows has no GPU engine counters.</summary>
    internal static Reading? Latest { get { lock (gate) return latest; } }

    /// <summary>The busiest engine when the use of the given processes is added up per engine; null while not measured or for no process.</summary>
    internal static double? Busiest(Reading? reading, IReadOnlyCollection<uint> pids)
    {
        if (reading is null || pids.Count == 0) return null;
        var sums = new Dictionary<string, double>();
        foreach (uint pid in pids)
            if (reading.Engines.TryGetValue(pid, out var engines))
                foreach (var (engine, value) in engines) sums[engine] = sums.GetValueOrDefault(engine) + value;
        return sums.Count == 0 ? 0 : Math.Min(100, sums.Values.Max());
    }

    /// <summary>Reads every <paramref name="milliseconds"/> while <paramref name="on"/>; calling it again with the same values does nothing.</summary>
    internal static void Run(bool on, uint milliseconds)
    {
        lock (gate) {
            if (!on || unavailable) {
                if (timer is null) return;
                timer.Dispose(); timer = null; period = 0; latest = null;
                return;
            }
            if (timer is not null && period == milliseconds) return;
            // The counter is a rate: the first read after a (re)start covers the whole pause, so it is not shown.
            period = milliseconds; primed = false;
            if (timer is null) timer = new Timer(_ => Read(), null, 0, milliseconds);
            else timer.Change(0, milliseconds);
        }
    }

    private static void Read()
    {
        if (Interlocked.Exchange(ref reading, 1) == 1) return;
        try {
            if (query == 0 && !Open()) { lock (gate) { unavailable = true; latest = null; timer?.Dispose(); timer = null; } return; }
            var values = Collect();
            lock (gate) { if (timer is not null && primed) latest = values; primed = true; }
        } finally { Volatile.Write(ref reading, 0); }
    }

    private static bool Open()
    {
        if (PdhOpenQueryW(null, 0, out query) != 0) { query = 0; return false; }
        if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out counter) == 0) return true;
        PdhCloseQuery(query); query = 0; return false;
    }

    private static Reading? Collect()
    {
        // With no GPU Engine instance at all Windows answers PDH_NO_DATA: no process uses a GPU engine.
        uint collected = PdhCollectQueryData(query);
        if (collected == NoData) return new([], []);
        if (collected != 0) return null;
        uint size = 0;
        uint status = PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap100, ref size, out _, 0);
        if (status == NoData || status == 0 && size == 0) return new([], []);
        if (status != MoreData || size == 0) return null;
        nint buffer = Marshal.AllocHGlobal((int)size);
        try {
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap100, ref size, out uint count, buffer) != 0) return null;
            return Parse(buffer, count);
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Decodes <paramref name="count"/> PDH_FMT_COUNTERVALUE_ITEM_W entries (24 bytes each) at <paramref name="buffer"/>.</summary>
    internal static Reading Parse(nint buffer, uint count)
    {
        var result = new Dictionary<uint, double>(); var engines = new Dictionary<uint, Dictionary<string, double>>();
        // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer, then CStatus and the double at offset 16 of the value.
        for (int i = 0; i < count; ++i) {
            nint item = buffer + i * 24;
            if (Marshal.ReadInt32(item, 8) is not (0 or 1)) continue;
            string? name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
            if (name is null || Pid(name) is not { } pid) continue;
            double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
            if (!double.IsFinite(value) || value < 0) continue;
            value = Math.Min(value, 100);
            if (value > result.GetValueOrDefault(pid)) result[pid] = value;
            // The engine is the rest of the instance name: adapter, engine index and type.
            if (!engines.TryGetValue(pid, out var own)) engines[pid] = own = [];
            string engine = name[(name.IndexOf('_', 4) + 1)..];
            own[engine] = own.GetValueOrDefault(engine) + value;
        }
        return new(result, engines);
    }

    /// <summary>The PID of an instance named like "pid_1234_luid_0x00000000_0x0000C3E6_phys_0_eng_0_engtype_3D".</summary>
    internal static uint? Pid(string? instance)
    {
        if (instance is null || !instance.StartsWith("pid_", StringComparison.Ordinal)) return null;
        int end = instance.IndexOf('_', 4);
        return uint.TryParse(instance.AsSpan(4, (end < 0 ? instance.Length : end) - 4), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out uint pid) && pid != 0 ? pid : null;
    }

    internal static void Check()
    {
        if (Pid("pid_1234_luid_0x00000000_0x0000C3E6_phys_0_eng_0_engtype_3D") != 1234 || Pid("pid_0_luid_x") is not null
            || Pid("luid_0x0_pid_5") is not null || Pid("pid_x_luid") is not null) throw new InvalidOperationException("GPU engine instance names were not parsed.");
        if (Pid("pid_7") != 7 || Pid("pid_4294967296_x") is not null || Pid("pid_-1_x") is not null || Pid(null) is not null)
            throw new InvalidOperationException("GPU engine instance name edge cases were not handled.");
        var synthetic = new Reading([], new() {
            [1] = new() { ["A"] = 30, ["B"] = 10 }, [2] = new() { ["B"] = 25 }, [3] = new() { ["A"] = 90 }, [4] = new() { ["A"] = 20 }
        });
        if (Busiest(synthetic, [1u, 2u]) != 35 || Busiest(synthetic, [1u, 3u, 4u]) != 100 || Busiest(synthetic, [99u]) != 0
            || Busiest(synthetic, []) is not null || Busiest(null, [1u]) is not null)
            throw new InvalidOperationException("The busiest GPU engine of several processes was not summed per engine.");
        CheckParse();
    }

    private static void CheckParse()
    {
        string[] names = ["pid_7_luid_0x0_0x1_phys_0_eng_0_engtype_3D", "pid_7_luid_0x0_0x1_phys_0_eng_1_engtype_Copy", "pid_7_luid_0x0_0x1_phys_0_eng_0_engtype_3D",
            "pid_8_luid_0x0_0x1_phys_0_eng_0_engtype_3D", "pid_9_luid_0x0_0x1_phys_0_eng_0_engtype_3D", "pid_0_luid_x", "pid_10_luid_0x0_0x1_phys_0_eng_0_engtype_3D"];
        double[] values = [20, 5, 30, 150, 40, 50, double.NaN];
        int[] statuses = [0, 1, 0, 0, 2, 0, 0];
        nint buffer = Marshal.AllocHGlobal(names.Length * 24);
        var strings = new nint[names.Length];
        try {
            for (int i = 0; i < names.Length; ++i) {
                strings[i] = Marshal.StringToHGlobalUni(names[i]);
                Marshal.WriteIntPtr(buffer, i * 24, strings[i]);
                Marshal.WriteInt32(buffer, i * 24 + 8, statuses[i]);
                Marshal.WriteInt64(buffer, i * 24 + 16, BitConverter.DoubleToInt64Bits(values[i]));
            }
            var parsed = Parse(buffer, (uint)names.Length);
            // PID 7: busiest single instance 30 and 3D summed over both instances (50); PID 8 is capped at 100;
            // PID 9 (bad status), PID 0 and a NaN value are skipped.
            if (parsed.ByProcess.Count != 2 || parsed.ByProcess[7] != 30 || parsed.ByProcess[8] != 100
                || parsed.Engines.Count != 2 || parsed.Engines[7].Count != 2 || parsed.Engines[7].Values.Sum() != 55
                || parsed.Engines[7].Values.Max() != 50 || parsed.Engines[8].Values.Single() != 100)
                throw new InvalidOperationException("GPU counter items were not decoded.");
        } finally {
            foreach (nint text in strings) Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(buffer);
        }
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? source, nint user, out nint query);
    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint items);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);
}
