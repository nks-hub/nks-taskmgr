using System.Globalization;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What the user chose for the history on disk; the three values live in the session under the keys of their settings rows.</summary>
internal readonly record struct HistorySettings(bool Enabled, uint Days, uint Megabytes)
{
    internal const string EnabledKey = "history", DaysKey = "history-days", SizeKey = "history-size";
    internal const uint DefaultDays = NativeHistoryStore.DefaultRetentionDays, MaximumDays = 3660;
    internal const uint DefaultMegabytes = (uint)(NativeHistoryStore.DefaultRetentionBytes >> 20), MinimumMegabytes = 64, MaximumMegabytes = 1 << 20;
    internal static readonly HistorySettings Default = new(true, DefaultDays, DefaultMegabytes);
    internal static readonly uint[] DayChoices = [1, 7, 14, 30, 60, 90, 180, 365];
    internal static readonly uint[] SizeChoices = [256, 512, 1024, 2048, 5120, 10_240, 20_480];

    internal ulong Bytes => (ulong)Megabytes << 20;

    /// <summary>
    /// Reads the session. Only "0" switches the recording off, so a session saved before the setting existed records. A
    /// number that cannot be read is the default; one outside the limits of the store is moved to the nearest limit.
    /// </summary>
    internal static HistorySettings Parse(IReadOnlyDictionary<string, string> saved) => new(saved.GetValueOrDefault(EnabledKey) != "0",
        Number(saved.GetValueOrDefault(DaysKey), DefaultDays, 1, MaximumDays), Number(saved.GetValueOrDefault(SizeKey), DefaultMegabytes, MinimumMegabytes, MaximumMegabytes));

    private static uint Number(string? text, uint fallback, uint minimum, uint maximum) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? (uint)Math.Clamp(value, minimum, maximum) : fallback;

    internal void Save(Dictionary<string, string> values)
    {
        values[EnabledKey] = Enabled ? "1" : "0";
        values[DaysKey] = Days.ToString(CultureInfo.InvariantCulture); values[SizeKey] = Megabytes.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The values a list offers: the usual ones, and the current one in its place when the session holds another.</summary>
    internal static uint[] Choices(uint[] usual, uint current) => Array.IndexOf(usual, current) >= 0 ? usual : [.. usual.Append(current).Order()];

    internal static string SizeText(uint megabytes) => megabytes < 1024 ? megabytes.ToString(Loc.Culture) + " MiB"
        : (megabytes / 1024d).ToString(megabytes % 1024 == 0 ? "N0" : "N1", Loc.Culture) + " GiB";

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistorySettings From(params string[] lines) => Parse(lines.Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1]));
        Require(From() == Default && Default == new HistorySettings(true, 30, 2048) && Default.Bytes == 2UL << 30, "The history is not recorded for 30 days and 2 GiB unless the session says otherwise.");
        Require(From("history=0").Enabled == false && From("history=1").Enabled && From("history=").Enabled && From("history=no").Enabled && From("history=00").Enabled,
            "Something else than 0 switched the recording off.");
        Require(From("history-days=7").Days == 7 && From("history-days=0").Days == 1 && From("history-days=3660").Days == 3660 && From("history-days=3661").Days == 3660
            && From("history-days=99999999999999999999999").Days == 30 && From("history-days=-5").Days == 30 && From("history-days=7.5").Days == 30
            && From("history-days= 7").Days == 30 && From("history-days=").Days == 30 && From("history-days=x").Days == 30 && From("history-days=18446744073709551615").Days == 3660,
            "A damaged number of days was not replaced by the default or moved to the nearest limit.");
        Require(From("history-size=512").Megabytes == 512 && From("history-size=1").Megabytes == 64 && From("history-size=0").Megabytes == 64
            && From("history-size=1048576").Megabytes == 1 << 20 && From("history-size=1048577").Megabytes == 1 << 20 && From("history-size=2 GiB").Megabytes == 2048
            && From("history-size=+512").Megabytes == 2048 && From("history-size=0x200").Megabytes == 2048 && new HistorySettings(true, 1, 1 << 20).Bytes == 1UL << 40,
            "A damaged size limit was not replaced by the default or moved to the nearest limit.");
        var values = new Dictionary<string, string>();
        var custom = new HistorySettings(false, 45, 3000);
        custom.Save(values);
        Require(values.Count == 3 && Parse(values) == custom && values[EnabledKey] == "0" && values[DaysKey] == "45" && values[SizeKey] == "3000", "The history settings do not survive the session.");
        Require(ReferenceEquals(Choices(DayChoices, 30), DayChoices) && Choices(DayChoices, 45).SequenceEqual<uint>([1, 7, 14, 30, 45, 60, 90, 180, 365])
            && Choices(SizeChoices, 64)[0] == 64 && Choices(SizeChoices, 1 << 20)[^1] == 1 << 20 && Array.IndexOf(DayChoices, DefaultDays) >= 0 && Array.IndexOf(SizeChoices, DefaultMegabytes) >= 0,
            "A value from the session is missing from its list, or the default is.");
        Require(SizeText(256) == 256.ToString(Loc.Culture) + " MiB" && SizeText(2048) == 2.ToString("N0", Loc.Culture) + " GiB" && SizeText(1536) == 1.5.ToString("N1", Loc.Culture) + " GiB"
            && SizeText(1 << 20) == 1024.ToString("N0", Loc.Culture) + " GiB", "A size limit is not named in its natural unit.");
    }
}

internal enum HistoryDiskStage { Absent, Opening, Open, Failed }

/// <summary>What the worker last learned about the store; the UI thread reads it without touching the disk.</summary>
/// <param name="Stage">Absent means this launch never opens the store: a QA or diagnostic launch.</param>
/// <param name="Readable">A store is open, so reading works whatever the state of writing.</param>
/// <param name="DayBytes">Average size of the newest whole days at full resolution; 0 while there is none to judge by.</param>
internal sealed record HistoryDiskState(HistoryDiskStage Stage, bool Enabled, bool Readable, HistoryStoreErrorKind Error, uint WindowsError,
    HistoryWriterState Writer, uint WriterError, long RetryInMs, HistoryStoreInfo Info, ulong DayBytes)
{
    internal static readonly HistoryDiskState Absent = new(HistoryDiskStage.Absent, false, false, HistoryStoreErrorKind.None, 0, HistoryWriterState.Off, 0, 0, default, 0);
    internal const int EstimateDays = 7;

    /// <summary>The day of an instant on the calendar of the store: YYYYMMDD in UTC.</summary>
    internal static uint DayOf(long unixMs)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;
        return (uint)(date.Year * 10_000 + date.Month * 100 + date.Day);
    }

    /// <summary>
    /// What one day takes on this machine: the average of the newest whole days. Today is still growing and merged days
    /// are a fraction of what they were, so neither counts; with no other day there is no estimate.
    /// </summary>
    internal static ulong DayEstimate(ReadOnlySpan<HistoryDay> days, uint today)
    {
        ulong sum = 0; int counted = 0;
        for (int i = days.Length - 1; i >= 0 && counted < EstimateDays; --i) {
            if (days[i].Day >= today || days[i].Merged != 0 || days[i].Readable == 0 || days[i].Bytes == 0) continue;
            sum += days[i].Bytes; ++counted;
        }
        return counted == 0 ? 0 : sum / (ulong)counted;
    }

    /// <summary>The state line of the settings: what stops the recording, when something does, and what is stored.</summary>
    internal string Text()
    {
        if (Stage == HistoryDiskStage.Absent) return Loc.T("V tomto spuštění se historie nezaznamenává ani nečte.");
        if (Stage == HistoryDiskStage.Opening) return Loc.T("Zjišťuji stav historie…");
        string stored = Info.Days == 0 || Info.Bytes == 0 ? Loc.T("Nic není uloženo.")
            : Info.FirstMs <= 0 ? Loc.F("Uloženo {0}.", Display.Bytes(Info.Bytes))
            : DayBytes == 0 ? Loc.F("Uloženo {0} od {1}, na odhad za den je zatím málo dat.", Display.Bytes(Info.Bytes), Since())
            : Loc.F("Uloženo {0} od {1}, asi {2} za den.", Display.Bytes(Info.Bytes), Since(), Display.Bytes(DayBytes));
        if (Stage == HistoryDiskStage.Failed)
            return (Error == HistoryStoreErrorKind.Untrusted ? Loc.T("Nezaznamenává se: složka historie byla odmítnuta, protože v cestě k ní je odkaz.")
                : Error == HistoryStoreErrorKind.Unsupported ? Loc.T("Nezaznamenává se: historii zapsala novější verze aplikace.")
                : Loc.F("Nezaznamenává se: složku historie nelze otevřít (chyba Windows {0}).", WindowsError)) + (Readable ? " " + stored : "");
        if (!Enabled) return Loc.T("Záznam je vypnutý.") + " " + stored;
        return Writer switch {
            HistoryWriterState.OtherProcess => Loc.T("Zapisuje jiná spuštěná instance aplikace, tato historii jen čte.") + " " + stored,
            HistoryWriterState.Refused => Loc.F("Nezaznamenává se: soubor historie byl odmítnut, protože není běžným souborem. Další pokus za {0}.", Retry()) + " " + stored,
            HistoryWriterState.Failed => Loc.F("Nezaznamenává se: zápis na disk selhal (chyba Windows {0}). Další pokus za {1}.", WriterError, Retry()) + " " + stored,
            _ => stored
        };
    }

    private string Since() => HistoryRange.Day(DateTimeOffset.FromUnixTimeMilliseconds(Info.FirstMs).LocalDateTime);
    private string Retry() => HistoryRange.Duration(Math.Max(1000, RetryInMs));

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistoryDay Day(uint day, ulong bytes, bool merged = false, bool readable = true) => new() { Day = day, Bytes = bytes, Merged = merged ? 1u : 0, Readable = readable ? 1u : 0, FrameSeconds = merged ? 60u : 5 };
        Require(DayOf(0) == 19_700_101 && DayOf(1_930_000_000_000) == 20_310_227 && DayOf(1_930_000_000_000 + 86_400_000) == 20_310_228, "An instant was put on the wrong day of the store.");
        Require(DayEstimate([], 20_310_305) == 0 && DayEstimate([Day(20_310_305, 900)], 20_310_305) == 0 && DayEstimate([Day(20_310_304, 600), Day(20_310_305, 900)], 20_310_305) == 600
            && DayEstimate([Day(20_310_301, 50, merged: true), Day(20_310_302, 1000), Day(20_310_303, 0), Day(20_310_304, 3000, readable: false), Day(20_310_305, 5000)], 20_310_305) == 1000
            && DayEstimate([Day(20_310_303, 100), Day(20_310_304, 300), Day(20_310_306, 99_999)], 20_310_305) == 200, "The size of a day is not judged by whole days at full resolution alone.");
        var nine = new HistoryDay[9];
        for (int i = 0; i < nine.Length; ++i) nine[i] = Day(20_310_301 + (uint)i, i < 2 ? 1_000_000UL : 70);
        Require(DayEstimate(nine, 20_310_320) == 70, "Days older than the newest week count towards the size of a day.");

        var info = new HistoryStoreInfo { FirstMs = new DateTimeOffset(new DateTime(2031, 6, 9, 8, 0, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds(), LastMs = 1, Bytes = 3UL << 30, Days = 12 };
        var running = new HistoryDiskState(HistoryDiskStage.Open, true, true, HistoryStoreErrorKind.None, 0, HistoryWriterState.Running, 0, 0, info, 40UL << 20);
        string size = Display.Bytes(3UL << 30), since = HistoryRange.Day(new DateTime(2031, 6, 9)), stored = Loc.F("Uloženo {0} od {1}, asi {2} za den.", size, since, Display.Bytes(40UL << 20));
        Require(running.Text() == stored && stored.Contains(size, StringComparison.Ordinal) && stored.Contains(since, StringComparison.Ordinal) && stored.Contains(Display.Bytes(40UL << 20), StringComparison.Ordinal),
            "The state of a running recording does not say how much is stored, from when and how much a day takes.");
        string early = (running with { DayBytes = 0 }).Text();
        Require(early == Loc.F("Uloženo {0} od {1}, na odhad za den je zatím málo dat.", size, since) && early != stored, "A store too young to judge a day by still names an estimate.");
        Require((running with { Info = default }).Text() == Loc.T("Nic není uloženo.") && (running with { Info = new() { Days = 2, Bytes = 500 } }).Text() == Loc.F("Uloženo {0}.", Display.Bytes(500)),
            "An empty store, or one without a readable frame, is not named as such.");
        string other = (running with { Writer = HistoryWriterState.OtherProcess }).Text(), off = (running with { Enabled = false, Writer = HistoryWriterState.Off }).Text();
        string failed = (running with { Writer = HistoryWriterState.Failed, WriterError = 112, RetryInMs = 45_000 }).Text();
        string refused = (running with { Writer = HistoryWriterState.Refused, RetryInMs = 30_000 }).Text();
        Require(other.StartsWith(Loc.T("Zapisuje jiná spuštěná instance aplikace, tato historii jen čte."), StringComparison.Ordinal) && other.EndsWith(stored, StringComparison.Ordinal)
            && off.StartsWith(Loc.T("Záznam je vypnutý."), StringComparison.Ordinal) && off.EndsWith(stored, StringComparison.Ordinal)
            && failed.Contains("112", StringComparison.Ordinal) && failed.Contains(HistoryRange.Duration(45_000), StringComparison.Ordinal) && failed.EndsWith(stored, StringComparison.Ordinal)
            && refused.Contains(HistoryRange.Duration(30_000), StringComparison.Ordinal) && refused.EndsWith(stored, StringComparison.Ordinal)
            && new[] { stored, other, off, failed, refused }.Distinct().Count() == 5, "The state line does not say plainly why nothing is recorded.");
        var closed = new HistoryDiskState(HistoryDiskStage.Failed, true, false, HistoryStoreErrorKind.Untrusted, 0, HistoryWriterState.Off, 0, 0, default, 0);
        Require(closed.Text() == Loc.T("Nezaznamenává se: složka historie byla odmítnuta, protože v cestě k ní je odkaz.")
            && (closed with { Error = HistoryStoreErrorKind.Io, WindowsError = 5 }).Text().Contains('5') && (closed with { Error = HistoryStoreErrorKind.Unsupported }).Text() != closed.Text()
            && (closed with { Error = HistoryStoreErrorKind.Io, WindowsError = 5, Readable = true, Info = info }).Text().Contains(size, StringComparison.Ordinal)
            && Absent.Text() == Loc.T("V tomto spuštění se historie nezaznamenává ani nečte.") && (Absent with { Stage = HistoryDiskStage.Opening }).Text() == Loc.T("Zjišťuji stav historie…"),
            "A folder that was refused or cannot be opened, or a launch without history, is not named.");
        Require((running with { Writer = HistoryWriterState.Failed, WriterError = 5, RetryInMs = 0 }).Text().Contains(HistoryRange.Duration(1000), StringComparison.Ordinal), "A retry that is due shows no time.");
    }
}

/// <summary>Reading the processes of the history on disk; the metrics are named by their place in <see cref="HistoryDisk.ProcessMetrics"/>.</summary>
internal static class HistoryProcesses
{
    internal const uint Limit = 256;

    /// <summary>The average of one metric of a stored process, or its highest sample; null where it was not measured.</summary>
    internal static double? Value(HistoryProcessRecord record, ushort[] metrics, int metric, bool maximum = false)
    {
        int position = Array.IndexOf(metrics, HistoryDisk.ProcessMetrics[metric]);
        if (position < 0 || position >= record.Average.Length || (record.ValidMask >> position & 1) == 0) return null;
        return maximum ? record.Maximum[position] : record.Average[position];
    }

    /// <summary>
    /// The processes of [fromMs, toMs) ranked by what they used of the given metrics together: the store ranks by each
    /// metric, and for more than one the lists are merged and ordered by the sum of average times presence. Blocks on the
    /// disk; null when the stretch has no frame with processes.
    /// </summary>
    internal static HistoryProcessResult? Rank(NativeHistoryStore store, long fromMs, long toMs, ReadOnlySpan<int> metrics)
    {
        HistoryProcessResult? first = null;
        var merged = new Dictionary<HistoryProcessIdentity, HistoryProcessRecord>();
        bool truncated = false;
        foreach (int metric in metrics) {
            if (store.QueryTopProcesses(fromMs, toMs, HistoryDisk.ProcessMetrics[metric], HistoryProcessOrder.Total, Limit) is not { } ranked) continue;
            if (metrics.Length == 1) return ranked;
            first ??= ranked;
            truncated |= ranked.Truncated;
            // A record holds every metric of its process, so the first list that names a process is enough.
            if (ranked.Metrics.AsSpan().SequenceEqual(first.Metrics)) foreach (var record in ranked.Processes) merged.TryAdd(record.Identity, record);
        }
        if (first is null) return null;
        var used = metrics.ToArray();
        // A process that lacks one of the metrics has no sum of them; it goes last instead of ranking by a part.
        double Score(HistoryProcessRecord record) => used.All(metric => Value(record, first.Metrics, metric) is not null)
            ? used.Sum(metric => Value(record, first.Metrics, metric) ?? 0) * record.PresenceMs : double.NegativeInfinity;
        return first with { Truncated = truncated, Processes = [.. merged.Values.OrderByDescending(Score).ThenBy(record => record.Identity.Pid).Take((int)Limit)] };
    }
}

/// <summary>
/// The history on disk as the window uses it. One worker thread makes every call that can touch the disk; the UI thread
/// hands in samples, which the store only keeps in memory, queues work and reads the state the worker published.
/// </summary>
internal sealed class HistoryDisk
{
    /// <summary>Metrics of a stored process, in the order of the values that <see cref="Submit"/> takes.</summary>
    internal static readonly ushort[] ProcessMetrics = [(ushort)HistoryProcessMetric.CpuPercent, (ushort)HistoryProcessMetric.WorkingSetBytes, (ushort)HistoryProcessMetric.PrivateBytes,
        (ushort)HistoryProcessMetric.ReadBytesPerSecond, (ushort)HistoryProcessMetric.WriteBytesPerSecond, (ushort)HistoryProcessMetric.NetworkBytesPerSecond];
    internal const int Cpu = 0, WorkingSet = 1, PrivateBytes = 2, Read = 3, Write = 4, Network = 5;
    private const uint FlushMs = 1500;

    private readonly string folder;
    private readonly Queue<(Action Run, Action Cancel)> jobs = new();
    private readonly ManualResetEventSlim ended = new(false);
    private NativeHistoryStore? store;
    private HistorySettings settings;
    private volatile NativeHistoryStore? opened;
    private volatile HistoryDiskState state;
    private bool closing;

    /// <summary>Starts the worker, which opens the store in <paramref name="folder"/> and applies the settings; nothing here waits for the disk.</summary>
    internal HistoryDisk(string folder, HistorySettings settings)
    {
        this.folder = folder; this.settings = settings;
        state = new(HistoryDiskStage.Opening, settings.Enabled, false, HistoryStoreErrorKind.None, 0, HistoryWriterState.Off, 0, 0, default, 0);
        Post(() => Configure(settings), () => { });
        new Thread(Work) { IsBackground = true, Name = "NKS history" }.Start();
    }

    internal HistoryDiskState State => state;

    /// <summary>The open store for the calls that never touch the disk: attaching it to the monitor and submitting samples.</summary>
    internal NativeHistoryStore? Opened => opened;

    internal void Apply(HistorySettings next) => Post(() => Configure(next), () => { });

    /// <summary>Asks the worker to read the state of the store again; a store that could not be opened is tried once more.</summary>
    internal void Refresh() => Post(() => { if (store is null) Configure(settings); else Publish(); }, () => { });

    /// <summary>
    /// Adds the processes of one refresh to the history; an empty list still counts as a refresh. <paramref name="coveredMs"/>
    /// is the time up to now that their rates were measured over, which decides the frame they belong to.
    /// </summary>
    internal void Submit(ReadOnlySpan<HistoryProcessSample> samples, uint coveredMs = 0)
    {
        if (opened is not { } target) return;
        try { target.SubmitProcesses(samples, coveredMs); }
        catch (Exception error) when (Expected(error)) { }
    }

    /// <summary>Runs a query on the worker. The task fails with the error of the store, or is cancelled when the store closes first.</summary>
    internal Task<T> Run<T>(Func<NativeHistoryStore, T> query)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => {
            try { done.SetResult(query(store ?? throw new InvalidOperationException("The history store is not open."))); }
            catch (Exception error) { done.SetException(error); }
        }, () => done.SetCanceled());
        return done.Task;
    }

    /// <summary>Deletes every stored day; a writer goes on in a new file.</summary>
    internal Task<HistoryDeleteResult> DeleteAll() => Run(target => {
        var result = target.DeleteAll();
        Publish();
        return result;
    });

    /// <summary>The errors a call into the store is expected to end with; anything else is a defect and is not swallowed.</summary>
    internal static bool Expected(Exception error) => error is NativeHistoryStoreException or NativeMonitorException or ObjectDisposedException
        or InvalidOperationException or OperationCanceledException or DllNotFoundException or EntryPointNotFoundException;

    /// <summary>
    /// Writes what is pending and closes the store on the worker, and waits for that no longer than <paramref name="waitMs"/>.
    /// Work still queued is cancelled. A disk that does not answer leaves the worker behind; the caller goes on either way.
    /// </summary>
    internal bool Close(int waitMs)
    {
        (Action Run, Action Cancel)[] dropped;
        lock (jobs) {
            if (closing) return ended.IsSet;
            closing = true; dropped = [.. jobs]; jobs.Clear();
            jobs.Enqueue((End, () => { }));
            Monitor.Pulse(jobs);
        }
        opened = null;
        foreach (var job in dropped) job.Cancel();
        return ended.Wait(waitMs);
    }

    private void Post(Action run, Action cancel)
    {
        lock (jobs) {
            if (!closing) { jobs.Enqueue((run, cancel)); Monitor.Pulse(jobs); return; }
        }
        cancel();
    }

    private void Work()
    {
        while (!ended.IsSet) {
            Action run;
            lock (jobs) {
                while (jobs.Count == 0) Monitor.Wait(jobs);
                run = jobs.Dequeue().Run;
            }
            run();
        }
    }

    private void Configure(HistorySettings next)
    {
        settings = next;
        try {
            if (store is null) {
                // A folder is made only for a recording that is on; with it off, a missing folder means nothing was ever stored.
                try { store = NativeHistoryStore.Open(folder, create: next.Enabled); }
                catch (NativeHistoryStoreException error) when (!next.Enabled && error.Kind == HistoryStoreErrorKind.Io && error.WindowsError is 2 or 3) {
                    state = new(HistoryDiskStage.Open, false, false, HistoryStoreErrorKind.None, 0, HistoryWriterState.Off, 0, 0, default, 0);
                    return;
                }
                opened = store;
            }
            store.Configure(next.Enabled, next.Days, next.Bytes, NativeHistoryStore.DefaultMergeAfterDays, ProcessMetrics);
            Publish();
        } catch (NativeHistoryStoreException error) {
            state = new(HistoryDiskStage.Failed, next.Enabled, store is not null, error.Kind, error.WindowsError, HistoryWriterState.Off, 0, 0, default, 0);
        } catch (Exception error) when (Expected(error)) {
            state = new(HistoryDiskStage.Failed, next.Enabled, store is not null, HistoryStoreErrorKind.Io, 0, HistoryWriterState.Off, 0, 0, default, 0);
        }
    }

    private void Publish()
    {
        if (store is not { } target) return;
        try {
            var status = target.GetStatus();
            var info = target.GetInfo();
            ulong day = HistoryDiskState.DayEstimate(target.ListDays(), HistoryDiskState.DayOf(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            state = new(HistoryDiskStage.Open, settings.Enabled, true, HistoryStoreErrorKind.None, 0, status.State, status.LastError, status.RetryInMs, info, day);
        } catch (NativeHistoryStoreException error) {
            state = new(HistoryDiskStage.Failed, settings.Enabled, true, error.Kind, error.WindowsError, HistoryWriterState.Off, 0, 0, default, 0);
        } catch (Exception error) when (Expected(error)) {
            state = new(HistoryDiskStage.Failed, settings.Enabled, true, HistoryStoreErrorKind.Io, 0, HistoryWriterState.Off, 0, 0, default, 0);
        }
    }

    private void End()
    {
        var target = store;
        store = null;
        try { target?.Flush(FlushMs); }
        catch (Exception error) when (Expected(error)) { }
        target?.Dispose();
        ended.Set();
    }

    /// <summary>Records into a store of its own in a temporary folder, closes it, opens it again and reads everything back.</summary>
    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static T Wait<T>(Task<T> task) => task.Wait(10_000) ? task.Result : throw new TimeoutException("The history worker did not answer.");
        static HistoryDiskState Settled(HistoryDisk disk)
        {
            SpinWait.SpinUntil(() => disk.State.Stage != HistoryDiskStage.Opening, 10_000);
            return disk.State;
        }
        HistorySettings.Check(); HistoryDiskState.Check();
        Require(ProcessMetrics.Length == 6 && ProcessMetrics[Cpu] == 1 && ProcessMetrics[WorkingSet] == 2 && ProcessMetrics[PrivateBytes] == 3 && ProcessMetrics[Read] == 4
            && ProcessMetrics[Write] == 5 && ProcessMetrics[Network] == 6, "The stored process metrics changed their order.");

        string root = Path.Combine(Path.GetTempPath(), "nks-history-check-" + Environment.ProcessId + "-" + Environment.TickCount64), folder = Path.Combine(root, "history");
        HistoryDisk? writer = null, reader = null;
        try {
            var silent = new HistoryDisk(folder, HistorySettings.Default with { Enabled = false });
            var absent = Settled(silent);
            Require(absent is { Stage: HistoryDiskStage.Open, Enabled: false, Readable: false } && silent.Opened is null && !Directory.Exists(root) && absent.Text().Contains(Loc.T("Nic není uloženo."), StringComparison.Ordinal),
                "A recording that is off made a folder, or a missing folder was reported as a failure.");
            var refused = silent.Run(target => target.GetInfo());
            Require(((IAsyncResult)refused).AsyncWaitHandle.WaitOne(10_000) && refused.IsFaulted && Expected(refused.Exception!.InnerException!), "A query without a store did not fail.");
            Require(silent.Close(10_000), "A worker without a store did not end.");

            writer = new HistoryDisk(folder, HistorySettings.Default with { Days = 3 });
            var started = Settled(writer);
            Require(started is { Stage: HistoryDiskStage.Open, Enabled: true, Readable: true, Writer: HistoryWriterState.Running } && started.Info.Days == 0 && writer.Opened is not null
                && started.Text() == Loc.T("Nic není uloženo."), "A new store did not start recording: " + started);
            HistorySeriesKey key = new(HistoryChannel.Primary, 0, 0, "check-resource", ""), second = new(HistoryChannel.Upload, 0, 0, "check-resource", "");
            HistoryProcessIdentity busy = new(new BootIdentifier(0x1111, 0x2222), 4242, GenerationKind.CreationTime, 77), idle = new(new BootIdentifier(0x1111, 0x2222), 4243, GenerationKind.SequenceNumber, 78);
            var samples = new HistoryProcessSample[2];
            samples[0] = new() { Identity = busy, Name = "check-busy.exe", ValidMask = 0b111111 };
            samples[0].Values[Cpu] = 50; samples[0].Values[WorkingSet] = 3 << 20; samples[0].Values[PrivateBytes] = 2 << 20; samples[0].Values[Read] = 4096; samples[0].Values[Write] = 8192; samples[0].Values[Network] = 1000;
            samples[1] = new() { Identity = idle, Name = "check-idle.exe", ValidMask = 0b000011 };
            samples[1].Values[Cpu] = 1.5; samples[1].Values[WorkingSet] = 9 << 20;
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Wait(writer.Run(target => {
                target.SubmitSeries([new(key, "", new Metric { Value = 25, State = SampleState.Valid }), new(second, "", new Metric { Value = 75, State = SampleState.Valid })]);
                return true;
            }));
            writer.Submit(samples);
            Require(Wait(writer.Run(target => target.Flush(10_000))), "The recording was not written.");
            writer.Refresh();
            var info = Wait(writer.Run(target => target.GetInfo()));
            Require(info.Days >= 1 && info.Bytes > 64 && Math.Abs(before - info.FirstMs) < 5000 && info.LastMs > info.FirstMs, "The store does not hold the frame that was written.");
            Require(writer.Close(10_000) && writer.Opened is null, "The store did not close in time.");
            writer = null;
            var cancelled = new HistoryDisk(folder, HistorySettings.Default);
            Settled(cancelled);
            using var entered = new ManualResetEventSlim(false);
            var slow = cancelled.Run(target => { entered.Set(); Thread.Sleep(200); return 1; });
            var queued = cancelled.Run(target => 2);
            Require(entered.Wait(10_000) && cancelled.Close(10_000) && queued.IsCanceled && cancelled.Run(target => 3).IsCanceled && Wait(slow) == 1,
                "Closing did not cancel the queued work or did not wait for the running one.");
            cancelled.Submit(samples); cancelled.Apply(HistorySettings.Default); cancelled.Refresh();
            Require(cancelled.Close(0), "A closed store did not stay closed.");

            // A folder that cannot be opened is tried again when the state is asked for, and recording starts once it can.
            string blocked = Path.Combine(root, "blocked");
            File.WriteAllText(blocked, "");
            var late = new HistoryDisk(blocked, HistorySettings.Default);
            var refusedOpen = Settled(late);
            Require(refusedOpen is { Stage: HistoryDiskStage.Failed, Readable: false, Enabled: true } && late.Opened is null && refusedOpen.Text().Length > 0
                && !refusedOpen.Text().Contains(Loc.T("Nic není uloženo."), StringComparison.Ordinal),
                "A file in place of the history folder was not reported as a failure: " + refusedOpen);
            File.Delete(blocked);
            late.Refresh();
            Require(SpinWait.SpinUntil(() => late.State.Stage == HistoryDiskStage.Open, 10_000) && late.State is { Readable: true, Writer: HistoryWriterState.Running } && late.Opened is not null,
                "A store that could not be opened at first was not opened on a later attempt: " + late.State);
            Require(late.Close(10_000), "The store opened late did not close.");

            reader = new HistoryDisk(folder, HistorySettings.Default with { Enabled = false });
            var reopened = Settled(reader);
            Require(reopened is { Stage: HistoryDiskStage.Open, Enabled: false, Readable: true, Writer: HistoryWriterState.Off, DayBytes: 0 } && reopened.Info.Days == info.Days && reopened.Info.Bytes >= info.Bytes
                && reopened.Info.FirstMs == info.FirstMs && reopened.Text().StartsWith(Loc.T("Záznam je vypnutý."), StringComparison.Ordinal)
                && reopened.Text().Contains(Display.Bytes(reopened.Info.Bytes), StringComparison.Ordinal),
                "A reopened store does not report what was recorded: " + reopened);
            var buckets = new HistoryBucket[6];
            Wait(reader.Run(target => { target.ReadSeriesSet([key, new(HistoryChannel.Primary, 0, 0, "check-absent", ""), second], info.FirstMs - 5000, info.FirstMs + 5000, buckets); return true; }));
            Require(buckets[0].State == HistoryBucketState.NoData && buckets[1] is { State: HistoryBucketState.Valid, Average: 25, Maximum: 25 } && buckets[2].State == HistoryBucketState.NoData
                && buckets[3].State == HistoryBucketState.NoData && buckets[5] is { State: HistoryBucketState.Valid, Average: 75 }, "The series were not read back after the store was reopened.");
            var instant = Wait(reader.Run(target => target.QueryProcessesAt(info.LastMs - 1, 0)));
            Require(instant is { Frames: 1 } && instant.Metrics.SequenceEqual(ProcessMetrics) && instant.Processes.Length == 2
                && instant.Processes.Single(entry => entry.Identity == busy) is { Name: "check-busy.exe", ValidMask: 0b111111 } first && first.Average[Cpu] == 50 && first.Average[Network] == 1000
                && instant.Processes.Single(entry => entry.Identity == idle) is { ValidMask: 0b000011 } last && last.Average[WorkingSet] == 9 << 20, "The processes of the recorded moment were not read back.");
            var top = Wait(reader.Run(target => HistoryProcesses.Rank(target, info.FirstMs, info.LastMs, [WorkingSet])));
            Require(top is { Truncated: false } && top.Processes.Length == 2 && top.Processes[0].Identity == idle && top.Processes[1].Identity == busy, "The processes of the recorded stretch were not ranked by memory.");
            var transfer = Wait(reader.Run(target => HistoryProcesses.Rank(target, info.FirstMs, info.LastMs, [Read, Write])));
            Require(transfer is { Processes: [{ } only] } && only.Identity == busy && HistoryProcesses.Value(only, transfer.Metrics, Read) == 4096 && HistoryProcesses.Value(only, transfer.Metrics, Write, true) == 8192
                && HistoryProcesses.Value(top!.Processes[0], top.Metrics, Read) is null && HistoryProcesses.Value(top.Processes[0], top.Metrics, WorkingSet) == 9 << 20
                && Wait(reader.Run(target => HistoryProcesses.Rank(target, info.FirstMs - 120_000, info.FirstMs - 60_000, [Cpu]))) is null,
                "Processes were not ranked by read and write together, a metric that was not measured got a value, or a stretch without frames was ranked.");
            var gaps = Wait(reader.Run(target => target.ReadGaps(info.FirstMs - 60_000, info.LastMs, 0, 8, out _)));
            Require(gaps is [{ Reason: HistoryGapReason.NoHistory } gap] && gap.StartMs == info.FirstMs - 60_000 && gap.EndMs == info.FirstMs, "The time before the recording is not a gap without history.");
            var removed = Wait(reader.DeleteAll());
            Require(removed is { DeletedFiles: >= 1, FailedFiles: 0 } && removed.DeletedBytes >= info.Bytes && reader.State.Info.Days == 0 && reader.State.Text().EndsWith(Loc.T("Nic není uloženo."), StringComparison.Ordinal),
                "Deleting the history left some behind, or the state still names it.");
            Require(reader.Close(10_000), "The reading store did not close in time.");
            reader = null;
        } finally {
            writer?.Close(10_000); reader?.Close(10_000);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
