using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

/// <summary>Resource use of one application over the history period, summed from the hourly SRUM records of the current user.</summary>
/// <param name="identity">How SRUM names the application: an NT image path, a service name or a package full name.</param>
/// <param name="kind">SRUM's identity type: 0 image path, 1 service, 2 package, 4 another named identity.</param>
internal sealed class AppUsage(string identity, int kind)
{
    internal string Identity { get; } = identity;
    internal int Kind { get; } = kind;
    /// <summary>Foreground plus background processor cycles.</summary>
    internal ulong Cycles { get; set; }
    internal ulong Sent { get; set; }
    internal ulong Received { get; set; }
    /// <summary>Bytes sent and received over connections Windows marked as metered.</summary>
    internal ulong Metered { get; set; }
}

/// <summary>
/// Reads the application history Task Manager shows from the System Resource Usage Monitor through srumapi.dll, which needs no
/// administrator: the database itself is locked by the Diagnostic Policy Service. The record layout is not documented; it is the one
/// srumapi's own SruFreeRecordSet walks and Task Manager reads (table 0 network, table 1 application resources, scope 1 own account).
/// </summary>
internal static unsafe partial class AppHistory
{
    /// <summary>Task Manager moves the period start forward so it never lies more than 30 days back.</summary>
    internal static readonly TimeSpan Period = TimeSpan.FromDays(30);
    private const uint NetworkTable = 0, ResourceTable = 1, OwnAccount = 1;

    /// <summary>The start of the shown period: 30 days back, or a later reset that is not in the future.</summary>
    internal static DateTime PeriodStart(DateTime nowUtc, DateTime? resetUtc) =>
        resetUtc is { } reset && reset <= nowUtc && reset > nowUtc - Period ? reset : nowUtc - Period;

    /// <summary>Processor time as h:mm:ss with whole hours; like Task Manager, any use under a second shows as one second.</summary>
    internal static string Duration(double seconds)
    {
        long whole = seconds is > 0 and < 1 ? 1 : (long)seconds;
        return FormattableString.Invariant($"{whole / 3600}:{whole / 60 % 60:00}:{whole % 60:00}");
    }

    /// <summary>Sums every record between the two UTC times; slow (seconds for a month of data), so it runs off the UI thread.</summary>
    internal static List<AppUsage> Read(DateTime startUtc, DateTime endUtc)
    {
        // srumapi talks to the service over COM and fails with CO_E_NOTINITIALIZED on a thread without an apartment.
        int com = CoInitializeEx(0, 0);
        try {
            var apps = NewTables();
            // Resource records keep the letter case of image paths while network records are lower case; the first spelling read is shown.
            foreach (uint table in new[] { ResourceTable, NetworkTable }) {
                SystemTime start = new(startUtc), end = new(endUtc);
                RecordSet* set = null;
                uint error = SruQueryStats(table, &start, &end, OwnAccount, &set);
                try {
                    if (error != 0) throw new Win32Exception((int)error);
                    Accumulate(table, set, apps);
                } finally { if (set is not null) SruFreeRecordSet(set); }
            }
            return [.. apps.SelectMany(kind => kind.Values)];
        } finally { if (com >= 0) CoUninitialize(); }
    }

    /// <summary>
    /// The clock rate Task Manager divides SRUM cycle counts by to show processor time: the highest rated speed of any processor.
    /// Null when Windows does not report it.
    /// </summary>
    internal static double? CyclesPerSecond()
    {
        // One PROCESSOR_POWER_INFORMATION of six ULONGs per processor; MaxMhz is the second.
        var info = new uint[6 * Math.Max(1, (int)GetActiveProcessorCount(0xffff))];
        fixed (uint* data = info)
            if (CallNtPowerInformation(11, null, 0, data, (uint)(info.Length * sizeof(uint))) != 0) return null;
        uint mhz = 0;
        for (int i = 1; i < info.Length; i += 6) mhz = Math.Max(mhz, info[i]);
        return mhz == 0 ? null : mhz * 1e6;
    }

    private static Dictionary<string, AppUsage>[] NewTables() =>
        [.. Enumerable.Range(0, 5).Select(_ => new Dictionary<string, AppUsage>(StringComparer.OrdinalIgnoreCase))];

    private static void Accumulate(uint table, RecordSet* set, Dictionary<string, AppUsage>[] apps)
    {
        if (set is null || set->Records is null) return;
        // The layout comes from one Windows build and is not documented: nothing is read through a pointer before the memory behind
        // it is known to be readable and the counts look like records, so another layout ends as an error instead of a crash.
        var memory = new ReadableMemory();
        if (set->Count > MaximumRecords || !memory.Covers(set->Records, (nuint)set->Count * (nuint)sizeof(Record))) throw new Win32Exception(ErrorInvalidData);
        for (uint i = 0; i < set->Count; ++i) {
            var record = set->Records + i;
            if (record->IdType is < 0 or > 4 || record->FieldCount > MaximumFields) throw new Win32Exception(ErrorInvalidData);
            // srumapi stores a name string only for these identity types.
            if (record->IdType is not (0 or 1 or 2 or 4) || record->Name is null || record->Fields is null) continue;
            int length = memory.TextLength(record->Name, MaximumName);
            if (length < 0 || !memory.Covers(record->Fields, (nuint)record->FieldCount * (nuint)sizeof(Field))) throw new Win32Exception(ErrorInvalidData);
            var name = new ReadOnlySpan<char>(record->Name, length);
            var lookup = apps[record->IdType].GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(name, out var app)) apps[record->IdType].Add(name.ToString(), app = new AppUsage(name.ToString(), record->IdType));
            ulong sent = 0, received = 0; bool metered = false;
            for (int f = 0; f < record->FieldCount; ++f) {
                var field = record->Fields + f;
                // Kind 1 holds 64 bits and kind 0 holds 32 bits; the other kinds point to strings or blobs.
                if (field->Kind is not (0 or 1)) continue;
                ulong value = field->Kind == 1 ? field->Value : (uint)field->Value;
                if (table == ResourceTable) { if (field->Id is 0 or 1) app.Cycles += value; }
                else if (field->Id == 2) metered = (value & 1) != 0;
                else if (field->Id == 3) sent = value;
                else if (field->Id == 4) received = value;
            }
            app.Sent += sent; app.Received += received;
            if (metered) app.Metered += sent + received;
        }
    }

    private const int ErrorInvalidData = 13, MaximumFields = 256, MaximumName = 32768;
    private const uint MaximumRecords = 16_000_000;

    /// <summary>Answers whether addresses are committed, readable memory; keeps the last region, since the records sit together.</summary>
    private struct ReadableMemory
    {
        private nuint start, end;

        internal bool Covers(void* address, nuint size)
        {
            nuint from = (nuint)address, to = from + size;
            if (address is null || to < from) return false;
            while (from < to) {
                if (from < start || from >= end) {
                    MemoryBasicInformation info;
                    if (VirtualQuery((void*)from, &info, (nuint)sizeof(MemoryBasicInformation)) == 0 || info.State != MemCommit
                        || (info.Protect & (PageNoAccess | PageGuard)) != 0 || info.Protect == 0) return false;
                    start = info.BaseAddress; end = info.BaseAddress + info.RegionSize;
                }
                from = end;
            }
            return true;
        }

        /// <summary>Characters before the terminating zero, or -1 when the text is not readable or longer than <paramref name="maximum"/>.</summary>
        internal int TextLength(char* text, int maximum)
        {
            for (int length = 0; length <= maximum; ++length) {
                if (!Covers(text + length, sizeof(char))) return -1;
                if (text[length] == 0) return length;
            }
            return -1;
        }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var probe = new ReadableMemory(); char* held = stackalloc char[4]; held[0] = 'a'; held[1] = 'b'; held[2] = ' ';
        Require(probe.Covers(held, 8) && probe.TextLength(held, 8) == 2 && probe.TextLength(held, 1) == -1 && !probe.Covers(null, 1) && !probe.Covers((void*)16, 8)
            && !probe.Covers((void*)nuint.MaxValue, 8) && probe.TextLength((char*)16, 8) == -1, "Unreadable memory passed the history record check.");
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        Require(PeriodStart(now, null) == now - Period && PeriodStart(now, now.AddDays(-2)) == now.AddDays(-2)
            && PeriodStart(now, now.AddDays(-40)) == now - Period && PeriodStart(now, now.AddMinutes(5)) == now - Period,
            "The history period does not start 30 days back or at a valid reset.");
        Require(Duration(0) == "0:00:00" && Duration(0.2) == "0:00:01" && Duration(59.9) == "0:00:59" && Duration(698594.7) == "194:03:14",
            "Processor time was not formatted as h:mm:ss.");
        string[] names = [@"\Device\HarddiskVolume3\App\App.exe", @"\device\harddiskvolume3\app\app.exe", "DiagTrack", "Vendor.App_1.0.0.0_x64__abc"];
        var strings = names.Select(Marshal.StringToHGlobalUni).ToArray();
        var fields = (Field*)NativeMemory.AllocZeroed(16, (nuint)sizeof(Field));
        var records = (Record*)NativeMemory.AllocZeroed(5, (nuint)sizeof(Record));
        try {
            void Set(int index, ushort id, int kind, ulong value) { fields[index].Id = id; fields[index].Kind = kind; fields[index].Value = value; }
            void Use(int record, int idType, int name, int first, ushort count) {
                records[record].IdType = idType; records[record].Name = (char*)strings[name]; records[record].Fields = fields + first; records[record].FieldCount = count;
            }
            // Resources: foreground and background cycles add up, context switches (id 3) do not, and a blob field is skipped.
            Set(0, 0, 1, 3_000_000_000); Set(1, 1, 1, 1_000_000_000); Set(2, 3, 0, 77); Set(3, 0, 2, 999);
            Use(0, 0, 0, 0, 4);
            var apps = NewTables();
            var set = new RecordSet { Count = 1, Records = records };
            Accumulate(ResourceTable, &set, apps);
            // Network: the lower-case path joins the resource row; the metered flag counts the service's traffic; a 32-bit kind drops high bits.
            Set(4, 0, 1, 0x6008000000000); Set(5, 2, 0, 0); Set(6, 3, 1, 1000); Set(7, 4, 1, 5000);
            Set(8, 2, 0, 1); Set(9, 3, 1, 200); Set(10, 4, 0, 0x1_0000_0300);
            Use(1, 0, 1, 4, 4); Use(2, 1, 2, 8, 3); Use(3, 2, 3, 6, 2);
            records[4] = records[2]; records[4].IdType = 3;
            set = new RecordSet { Count = 4, Records = records + 1 };
            Accumulate(NetworkTable, &set, apps);
            var all = apps.SelectMany(kind => kind.Values).ToDictionary(app => app.Identity);
            Require(all.Count == 3 && all[names[0]] is { Kind: 0, Cycles: 4_000_000_000, Sent: 1000, Received: 5000, Metered: 0 },
                "SRUM resource and network records of one image were not summed into one row.");
            Require(all["DiagTrack"] is { Kind: 1, Cycles: 0, Sent: 200, Received: 0x300, Metered: 0x3c8 }, "A metered service record was summed wrongly.");
            Require(all[names[3]] is { Kind: 2, Sent: 1000, Received: 5000, Metered: 0 }, "A package record was summed wrongly.");
            Require(sizeof(Record) == 0x40 && sizeof(Field) == 0x18 && sizeof(RecordSet) == 16 && sizeof(SystemTime) == 16, "The SRUM record layout changed.");
            var time = new SystemTime(now);
            Require(time.Year == 2026 && time.Month == 12 && time.Day == 9 && time.Hour == 10 && time.DayOfWeek == 3, "A UTC time was not converted to SYSTEMTIME.");
        } finally {
            NativeMemory.Free(fields); NativeMemory.Free(records);
            foreach (var text in strings) Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime(DateTime utc)
    {
        public ushort Year = (ushort)utc.Year, Month = (ushort)utc.Month, DayOfWeek = (ushort)utc.DayOfWeek, Day = (ushort)utc.Day,
            Hour = (ushort)utc.Hour, Minute = (ushort)utc.Minute, Second = (ushort)utc.Second, Milliseconds = (ushort)utc.Millisecond;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecordSet { public uint Count; public Record* Records; }

    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct Record
    {
        [FieldOffset(0x10)] public int IdType;
        [FieldOffset(0x18)] public char* Name;
        [FieldOffset(0x30)] public ushort FieldCount;
        [FieldOffset(0x38)] public Field* Fields;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x18)]
    private struct Field
    {
        [FieldOffset(0)] public ushort Id;
        [FieldOffset(4)] public int Kind;
        [FieldOffset(8)] public ulong Value;
    }

    [LibraryImport("srumapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint SruQueryStats(uint table, SystemTime* start, SystemTime* end, uint scope, RecordSet** set);

    [LibraryImport("srumapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void SruFreeRecordSet(RecordSet* set);

    private const uint MemCommit = 0x1000, PageNoAccess = 0x01, PageGuard = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nuint BaseAddress, AllocationBase; public uint AllocationProtect; public ushort PartitionId; public nuint RegionSize; public uint State, Protect, Type;
    }

    [LibraryImport("kernel32.dll")] private static partial nuint VirtualQuery(void* address, MemoryBasicInformation* info, nuint length);
    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint model);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("kernel32.dll")] private static partial uint GetActiveProcessorCount(ushort group);
    [LibraryImport("powrprof.dll")] private static partial int CallNtPowerInformation(int level, void* input, uint inputLength, void* output, uint outputLength);
}
