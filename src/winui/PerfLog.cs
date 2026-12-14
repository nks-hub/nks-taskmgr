using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI.Dispatching;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly PerfLog? perfLog = PerfLog.FromArguments();
    private long BeginPerfTick() => perfLog is null ? 0 : Stopwatch.GetTimestamp();
    private void MarkPerfModel(long token) => perfLog?.MarkModel(token);
    private void LapPerf(long token, string name) => perfLog?.Lap(token, name);
    private void EndPerfTick(long token) => perfLog?.EndTick(token, model, (int)view, WindowResting);

    private void ConfigurePerfLog()
    {
        if (perfLog is null) return;
        perfLog.Start(DispatcherQueue);
        Closed += (_, _) => perfLog.Close();
        EventHandler<object>? rendered = null;
        rendered = (_, _) => { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= rendered; PerfLog.Phase("first-render"); };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += rendered;
    }
}

/// <summary>
/// Diagnostic recorder for <c>--perf-log=&lt;absolute file&gt;</c>; <c>--perf-probe</c> adds the UI thread latency probe.
/// It writes comma separated lines: a <c>tick</c> line per refresh tick (wall time of the whole tick and of the model part,
/// the age of the newest process and resource data when the tick ends, the period between data frames), a <c>proc</c> line
/// every five seconds (collections per generation, allocated bytes, working set, private bytes) and, with the probe,
/// a <c>probe</c> line every five seconds with the histogram of how long a queued work item waited for the UI thread.
/// Lines are buffered in memory and written by a background thread, so the UI thread never touches the file.
/// </summary>
internal sealed class PerfLog
{
    private const int ProbeBuckets = 9;
    private static readonly double[] ProbeLimitsMs = [1, 4, 8, 16, 33, 50, 100, 250];
    private readonly string path;
    private readonly bool probe;
    private readonly StringBuilder pending = new(8192);
    private readonly object gate = new();
    private readonly long startedAt = Stopwatch.GetTimestamp();
    private readonly int[] histogram = new int[ProbeBuckets];
    private readonly ManualResetEventSlim stop = new(false);
    private Thread? writer, prober;
    private long modelStart, modelEnd, previousProcessTime, previousResourceTime;
    private double probeMaxMs;
    private int probeCount;
    private DispatcherQueueHandler? pong;
    private long lapAt;
    private bool firstData, firstRows;
    private long pongAt;
    private readonly ManualResetEventSlim ponged = new(false);

    private static readonly List<string> earlyPhases = [];
    private static bool Wanted => LaunchArguments.Current.Any(argument => argument.StartsWith("--perf-log=", StringComparison.Ordinal));

    /// <summary>
    /// Records a stage of the start as milliseconds since the process was created. Stages before the window exists are kept
    /// and written when the log opens; without <c>--perf-log</c> this does nothing.
    /// </summary>
    internal static void Phase(string name)
    {
        if (!Wanted) return;
        using var self = Process.GetCurrentProcess();
        string line = string.Create(CultureInfo.InvariantCulture, $"phase,{name},{(DateTime.UtcNow - self.StartTime.ToUniversalTime()).TotalMilliseconds:F1}\n");
        if (Instance is { } open) { lock (open.gate) open.pending.Append(line); return; }
        lock (earlyPhases) earlyPhases.Add(line);
    }

    /// <summary>The recorder of this process, or null without <c>--perf-log</c>; sources that run off the tick report through it.</summary>
    internal static PerfLog? Instance { get; private set; }

    internal static PerfLog? FromArguments()
    {
        string? target = LaunchArguments.Value(LaunchArguments.Current, "--perf-log=");
        if (string.IsNullOrEmpty(target) || !Path.IsPathFullyQualified(target)) return null;
        return Instance = new PerfLog(target, LaunchArguments.Current.Contains("--perf-probe", StringComparer.Ordinal));
    }

    /// <summary>Records a duration given in stopwatch ticks.</summary>
    internal void SourceTicks(string name, long ticks)
    {
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"src,{Elapsed:F1},{name},{Ms(ticks):F2}\n");
    }

    /// <summary>Records how long one round of a data source or one UI step took, from <paramref name="began"/> to now.</summary>
    internal void Source(string name, long began)
    {
        long end = Stopwatch.GetTimestamp();
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"src,{Ms(end - startedAt):F1},{name},{Ms(end - began):F2}\n");
    }

    private PerfLog(string path, bool probe) { this.path = path; this.probe = probe; }

    private double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private double Elapsed => Ms(Stopwatch.GetTimestamp() - startedAt);

    internal void Start(DispatcherQueue queue)
    {
        var assembly = typeof(App).Assembly;
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"start,{DateTimeOffset.UtcNow:O},version={assembly.GetName().Version},processors={Environment.ProcessorCount},probe={(probe ? 1 : 0)},qpc0={Ms(startedAt):F3}\n");
        lock (earlyPhases) lock (gate) foreach (string early in earlyPhases) pending.Append(early);
        writer = new Thread(WriterLoop) { IsBackground = true, Name = "perf-log" };
        writer.Start();
        if (!probe) return;
        pong = () => { Volatile.Write(ref pongAt, Stopwatch.GetTimestamp()); ponged.Set(); };
        prober = new Thread(() => ProbeLoop(queue)) { IsBackground = true, Name = "perf-probe" };
        prober.Start();
    }

    /// <summary>Records the time since the previous lap of this tick (or the tick start) under <paramref name="name"/> when it is at least half a millisecond.</summary>
    internal void Lap(long token, string name)
    {
        if (token == 0) return;
        long now = Stopwatch.GetTimestamp();
        double ms = Ms(now - (lapAt == 0 ? token : lapAt));
        lapAt = now;
        if (ms >= 0.5) lock (gate) pending.Append(CultureInfo.InvariantCulture, $"lap,{Ms(now - startedAt):F1},{name},{ms:F2}\n");
    }

    internal void MarkModel(long token)
    {
        if (token == 0) return;
        if (modelStart == 0) modelStart = Stopwatch.GetTimestamp(); else modelEnd = Stopwatch.GetTimestamp();
    }

    internal void EndTick(long token, MonitorModel model, int view, bool minimized)
    {
        if (token == 0) return;
        Lap(token, "tail"); lapAt = 0;
        long end = Stopwatch.GetTimestamp();
        long nowNs = NativeMonitor.MonotonicNowNs;
        double modelMs = modelStart != 0 && modelEnd >= modelStart ? Ms(modelEnd - modelStart) : -1;
        modelStart = modelEnd = 0;
        long processTime = model.ProcessTime, resourceTime = model.ResourceTime;
        if (!firstData && processTime > 0) { firstData = true; Phase("first-data"); }
        if (!firstRows && model.VisibleProcesses.Count > 0) { firstRows = true; Phase("first-rows"); }
        double processAge = processTime > 0 ? (nowNs - processTime) / 1e6 : -1, resourceAge = resourceTime > 0 ? (nowNs - resourceTime) / 1e6 : -1;
        double processPeriod = processTime != previousProcessTime && previousProcessTime > 0 ? (processTime - previousProcessTime) / 1e6 : -1;
        double resourcePeriod = resourceTime != previousResourceTime && previousResourceTime > 0 ? (resourceTime - previousResourceTime) / 1e6 : -1;
        bool newProcess = processTime != previousProcessTime, newResource = resourceTime != previousResourceTime;
        previousProcessTime = processTime; previousResourceTime = resourceTime;
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"tick,{Ms(end - startedAt):F1},{view},{(minimized ? 1 : 0)},{Ms(end - token):F2},{modelMs:F2},{(newProcess ? 1 : 0)},{(newResource ? 1 : 0)},{processAge:F1},{resourceAge:F1},{processPeriod:F1},{resourcePeriod:F1},{model.CollectionMs:F2},{model.Interval}\n");
    }

    private void ProbeLoop(DispatcherQueue queue)
    {
        while (!stop.IsSet) {
            ponged.Reset();
            long sent = Stopwatch.GetTimestamp();
            if (!queue.TryEnqueue(pong!)) return;
            if (!ponged.Wait(5000)) { lock (gate) pending.Append(CultureInfo.InvariantCulture, $"stall,{Elapsed:F1},5000+\n"); continue; }
            double wait = Ms(Volatile.Read(ref pongAt) - sent);
            int bucket = 0;
            while (bucket < ProbeLimitsMs.Length && wait >= ProbeLimitsMs[bucket]) ++bucket;
            lock (gate) { ++histogram[bucket]; ++probeCount; if (wait > probeMaxMs) probeMaxMs = wait; }
            if (wait >= 50) lock (gate) pending.Append(CultureInfo.InvariantCulture, $"stall,{Elapsed:F1},{wait:F1}\n");
            stop.Wait(20);
        }
    }

    private void WriterLoop()
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var text = new StreamWriter(file, new UTF8Encoding(false), 16384);
        long lastProc = 0;
        while (true) {
            bool last = stop.Wait(2000);
            long now = Stopwatch.GetTimestamp();
            if (last || Ms(now - lastProc) >= 5000) { lastProc = now; Sample(); }
            lock (gate) { text.Write(pending); pending.Clear(); }
            text.Flush();
            if (last) return;
        }
    }

    private void Sample()
    {
        using var self = Process.GetCurrentProcess();
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"proc,{Elapsed:F1},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalAllocatedBytes(false)},{self.WorkingSet64},{self.PrivateMemorySize64},{GC.GetTotalMemory(false)},{self.HandleCount},{self.Threads.Count}\n");
        if (!probe) return;
        string buckets;
        double max;
        int count;
        lock (gate) {
            buckets = string.Join(',', histogram); max = probeMaxMs; count = probeCount;
            Array.Clear(histogram); probeMaxMs = 0; probeCount = 0;
        }
        lock (gate) pending.Append(CultureInfo.InvariantCulture, $"probe,{Elapsed:F1},{count},{max:F1},{buckets}\n");
    }

    internal void Close()
    {
        stop.Set();
        writer?.Join(3000);
    }
}
