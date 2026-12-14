using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What a leak report is about. The first six are counters judged by the growth rule; when several hold for one process the first one names the report.</summary>
internal enum LeakKind : byte { Handles, PrivateMemory, Threads, GdiObjects, UserObjects, Children, Orphan }

/// <summary>Where a counter starts to be watched and how much it has to gain inside the window; a relative rule also asks for half of the first minimum.</summary>
internal readonly record struct LeakRule(uint Floor, uint Gain, bool Relative);

/// <summary>
/// Why a process is marked. For a growing counter <paramref name="From"/> is the lowest value of the first fifth of the
/// window and <paramref name="To"/> the newest one, memory in bytes; for an orphan <paramref name="To"/> counts the instances.
/// </summary>
internal readonly record struct LeakReport(LeakKind Kind, ulong From, ulong To, int Seconds, bool AtOnce = false)
{
    /// <summary>The state shown after the file name, in the way the suspended and efficiency states are.</summary>
    internal string Sign => Kind == LeakKind.Orphan ? Loc.T(" · osiřelý") : Loc.T(" · roste");

    /// <summary>One sentence for the tooltip and the screen reader: what grows, from how much to how much and over what time.</summary>
    internal string Text {
        get {
            static string Count(ulong value) => value.ToString("N0", Loc.Culture);
            string span = Seconds >= 60 ? Loc.F("{0} min", (Seconds + 30) / 60) : Loc.F("{0} s", Seconds);
            return Kind switch {
                LeakKind.Handles when AtOnce => Loc.F("Popisovačů je {0}, víc než {1}.", Count(To), Count(ProcessLeaks.HandleAtOnce)),
                LeakKind.Handles => Loc.F("Popisovačů přibývá: z {0} na {1} za {2}.", Count(From), Count(To), span),
                LeakKind.PrivateMemory => Loc.F("Soukromá paměť roste: z {0} na {1} za {2}.", Display.Bytes(From), Display.Bytes(To), span),
                LeakKind.Threads => Loc.F("Vláken přibývá: z {0} na {1} za {2}.", Count(From), Count(To), span),
                LeakKind.GdiObjects => Loc.F("Objektů GDI přibývá: z {0} na {1} za {2}.", Count(From), Count(To), span),
                LeakKind.UserObjects => Loc.F("Objektů USER přibývá: z {0} na {1} za {2}.", Count(From), Count(To), span),
                LeakKind.Children => Loc.F("Potomků přibývá: z {0} na {1} za {2}.", Count(From), Count(To), span),
                _ => Loc.F("Nadřazený proces skončil, {0} bez aktivity, stejných procesů je {1}.", span, Count(To))
            };
        }
    }
}

/// <summary>
/// One process as a sample sees it. <see cref="ProcessLeaks.Gap"/> stands for a counter that could not be read. A
/// <paramref name="Created"/> of zero marks a process without a verified lifetime: it is not watched, but it still
/// answers whether another process has a living parent.
/// </summary>
internal readonly record struct LeakReading(ProcessKey Key, string Name, uint ParentPid, ulong Created, uint Session,
    uint Handles, uint PrivateKiB, uint Threads, uint Gdi, uint User, uint CpuMs);

/// <summary>
/// Leak reports: marks processes whose counters keep growing, parents that pile up children and idle processes left
/// behind by a parent that ended. Every <see cref="PeriodSeconds"/> seconds the model hands the values of all processes to a
/// <see cref="LeakWatch"/>, which keeps the last <see cref="WindowSamples"/> samples of each process lifetime and judges
/// them. The time is the monotonic time of the process frame and always a parameter. What happens when things go wrong:
/// the computer sleeps, the collection is paused or the application hangs: the periods without a sample become gaps in
/// every series, a window with too many of them is not judged until it fills again, and a break as long as the window
/// starts over; a clock that does not count the sleep simply continues the series. A background read is not back by the
/// next sample: its values are gaps, no second read starts beside it, and a report that waits for its image path is
/// shown under the file name. The list of muted programs cannot be written: the program stays reported and the status
/// bar says so. A process ends or its PID is reused: the series belongs to the process key and goes with it.
/// </summary>
internal static class ProcessLeaks
{
    /// <summary>Stands for a value that was not read; it is never taken for zero.</summary>
    internal const uint Gap = uint.MaxValue;
    internal const int DefaultPeriodSeconds = 30;
    /// <summary>Samples in the window: 60 minutes at the default period.</summary>
    internal const int WindowSamples = 120;
    /// <summary>Samples a window needs before it is judged: 10 minutes.</summary>
    internal const int MinimumSamples = 20;
    /// <summary>Parts of the window whose minima have to rise; a minimum ignores the peaks of a cache that fills and empties.</summary>
    internal const int Parts = 5;
    /// <summary>Lowest r² of a straight line through the samples.</summary>
    internal const double MinimumFit = 0.8;
    /// <summary>A window is not judged when more than one sample in this many is a gap.</summary>
    internal const int GapShare = 5;

    // Handles: the numbers of the assignment. A thousand more within the hour is far above the churn of a browser or an IDE.
    internal const uint HandleFloor = 1000, HandleGain = 1000, HandleAtOnce = 100_000;
    // Private memory in KiB, from 1 GiB with 512 MiB gained: browser tabs stay under the floor, and an IDE or a database
    // server at steady work does not add half of itself and half a gibibyte within the hour.
    internal const uint PrivateFloorKiB = 1024 * 1024, PrivateGainKiB = 512 * 1024;
    // Threads from 500 with 250 gained: a pool that warms up adds tens of threads and returns them, a leak adds hundreds.
    internal const uint ThreadFloor = 500, ThreadGain = 250;
    // GDI objects from 2000 with 1000 gained, a tenth of the 10 000 Windows allows a process by default: at that pace the
    // quota is gone within a working day, while an IDE or Explorer holds a few thousand and returns them with its windows.
    internal const uint GdiFloor = 2000, GdiGain = 1000;
    // USER objects have the same default quota of 10 000, so the same numbers.
    internal const uint UserFloor = 2000, UserGain = 1000;
    // Children: the numbers of the assignment. The gain is absolute, because a parent with five children may well get a sixth.
    internal const uint ChildFloor = 15, ChildGain = 10;
    // Orphans: the numbers of the assignment. Next to no CPU is a thousandth of one processor, 600 ms in the ten minutes:
    // the timers of an idle program fit into it, real work does not.
    internal const int OrphanInstances = 5, OrphanIdleSamples = 20, OrphanCpuPerMille = 1;

    internal static LeakRule Rule(LeakKind kind) => kind switch {
        LeakKind.Handles => new(HandleFloor, HandleGain, true),
        LeakKind.PrivateMemory => new(PrivateFloorKiB, PrivateGainKiB, true),
        LeakKind.Threads => new(ThreadFloor, ThreadGain, true),
        LeakKind.GdiObjects => new(GdiFloor, GdiGain, true),
        LeakKind.UserObjects => new(UserFloor, UserGain, true),
        _ => new(ChildFloor, ChildGain, false)
    };

    /// <summary>QA switch with the seconds between two samples, 1 to 29; the window and the time before the first judgement shrink with it.</summary>
    internal const string QaSwitch = "--check-leaks=";
    /// <summary>Seconds between two samples.</summary>
    internal static int PeriodSeconds { get; } = Period(LaunchArguments.Value(LaunchArguments.Current, QaSwitch));

    /// <summary>Reads the value of <see cref="QaSwitch"/>; anything but a whole number from 1 to 29 gives the default.</summary>
    internal static int Period(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
        && seconds is >= 1 and < DefaultPeriodSeconds ? seconds : DefaultPeriodSeconds;

    internal const string SessionKey = "leaks";
    /// <summary>The switch of the whole feature; the model reads it on every tick, so it needs no event.</summary>
    internal static bool Enabled { get; set; } = true;
    /// <summary>Only "0" switches the reports off, so a session saved before the setting existed keeps them on.</summary>
    internal static bool Parse(string? text) => text != "0";
    internal static string Text(bool value) => value ? "1" : "0";

    internal static string Title => Loc.T("Hlásit úniky v procesech");
    internal static string Description => Loc.T("Označí proces, kterému dlouhodobě přibývají popisovače, paměť, vlákna, objekty nebo potomci.");
    internal static string Tip => Loc.T("Hodnotí posledních 60 minut, nejdřív po 10 minutách. Označí i nečinné procesy, které zůstaly po skončeném nadřazeném procesu. Důvod je v popisku názvu.");

    /// <summary>The sentence of the settings row that counts the muted programs.</summary>
    internal static string MutedText(int count) => count == 0 ? Loc.T("Žádný program není vyřazený.")
        : MainWindow.CountText(count, Loc.T("{0} program se nehlásí."), Loc.T("{0} programy se nehlásí."), Loc.T("{0} programů se nehlásí."));

    /// <summary>
    /// The growth rule over one window, oldest sample first. The window is cut into <see cref="Parts"/> equal parts; it grows
    /// when their minima never fall, the last one reaches the floor and exceeds the first by the required gain, and a straight
    /// line fits the samples. A window that is too short, has too many gaps or a part without any value is not judged.
    /// <paramref name="relative"/> is false for a series that is reported already, which then only has to keep its absolute gain.
    /// </summary>
    internal static bool Grows(ReadOnlySpan<uint> samples, LeakRule rule, bool relative, out uint from, out uint to)
    {
        from = to = 0;
        int count = samples.Length, gaps = 0, valid = 0;
        if (count < MinimumSamples) return false;
        Span<uint> minima = stackalloc uint[Parts];
        double origin = 0, sumX = 0, sumY = 0, sumXX = 0, sumYY = 0, sumXY = 0;
        for (int part = 0; part < Parts; ++part) {
            uint minimum = Gap;
            for (int i = part * count / Parts, end = (part + 1) * count / Parts; i < end; ++i) {
                uint value = samples[i];
                if (value == Gap) { ++gaps; continue; }
                if (value < minimum) minimum = value;
                // Values are taken relative to the first one, so the sums keep their precision for large counters.
                if (valid++ == 0) origin = value;
                double x = i, y = value - origin;
                sumX += x; sumY += y; sumXX += x * x; sumYY += y * y; sumXY += x * y;
                to = value;
            }
            if (minimum == Gap || part > 0 && minimum < minima[part - 1]) return false;
            minima[part] = minimum;
        }
        if (gaps * GapShare > count) return false;
        from = minima[0];
        uint last = minima[Parts - 1], required = relative ? Math.Max(rule.Gain, from / 2) : rule.Gain;
        if (last < rule.Floor || last - from < required) return false;
        double covariance = valid * sumXY - sumX * sumY, spreadX = valid * sumXX - sumX * sumX, spreadY = valid * sumYY - sumY * sumY;
        return covariance > 0 && spreadX > 0 && spreadY > 0 && covariance * covariance >= MinimumFit * spreadX * spreadY;
    }

    /// <summary>GDI and USER object counts of the processes that let themselves be asked, read on a pool thread.</summary>
    internal static Task<Dictionary<ProcessKey, ProcessQueries.GuiObjects>> StartGui(ProcessKey[] keys) => Task.Run(() => {
        var counts = new Dictionary<ProcessKey, ProcessQueries.GuiObjects>(keys.Length);
        foreach (var key in keys) if (ProcessFacts.ReadGuiObjects(key) is { } read) counts[key] = read;
        return counts;
    });

    /// <summary>Resolved image paths of the given processes, read on a pool thread; null where the process cannot be asked.</summary>
    internal static Task<(ProcessKey Key, string? Path)[]> StartPaths(ProcessKey[] keys) => Task.Run(() => {
        var paths = new (ProcessKey Key, string? Path)[keys.Length];
        for (int i = 0; i < keys.Length; ++i) {
            string? path = null;
            try { path = ProcessIcons.ImagePath(keys[i]); } catch (NativeMonitorException) { }
            paths[i] = (keys[i], path);
        }
        return paths;
    });

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long second = 1_000_000_000, period = DefaultPeriodSeconds * second, start = 5_000 * second;
        const LeakMuteSave saved = LeakMuteSave.Saved, full = LeakMuteSave.Full, failed = LeakMuteSave.Failed;

        Require(Parse(null) && Parse("") && Parse("1") && Parse("x") && !Parse("0") && Parse(Text(true)) && !Parse(Text(false))
            && Parse(SessionState.Parse(["view=processes"]).GetValueOrDefault(SessionKey)) && !Parse(SessionState.Parse(["leaks=0"]).GetValueOrDefault(SessionKey)),
            "The leak reports are not on unless the session switches them off.");
        Require(Period(null) == 30 && Period("") == 30 && Period("1") == 1 && Period("29") == 29 && Period("30") == 30 && Period("0") == 30
            && Period("31") == 30 && Period("-2") == 30 && Period("2s") == 30 && Period(" 2") == 30 && Period("2.5") == 30,
            "The QA period accepted a value outside 1 to 29 seconds.");
        Require(LaunchArguments.Parse(["gui", QaSwitch + "2"]).Independent && LaunchArguments.Filter(["gui", QaSwitch + "2"], true) is ["gui"]
            && LaunchArguments.Value(LaunchArguments.Filter(["gui", QaSwitch + "2"], false), QaSwitch) == "2",
            "The QA switch of the leak reports joined the single instance, or an elevated process kept it.");

        static uint[] Window(int count, Func<int, uint> value) { var samples = new uint[count]; for (int i = 0; i < count; ++i) samples[i] = value(i); return samples; }
        var handles = Rule(LeakKind.Handles);
        Require(Grows(Window(40, i => 1200 + 60 * (uint)i), handles, true, out uint from, out uint to) && from == 1200 && to == 3540,
            "Steady growth was not recognised, or not with its first minimum and its newest value.");
        Require(Grows(Window(20, i => 1000 + 250 * (uint)(i / 4)), handles, true, out _, out _)
            && !Grows(Window(20, i => i / 4 == 4 ? 1999 : 1000 + 250 * (uint)(i / 4)), handles, true, out _, out _),
            "The required gain of a thousand handles was not met exactly at the limit.");
        Require(!Grows(Window(20, i => i == 19 ? 2010u : 1000 + 240 * (uint)(i / 4)), handles, true, out _, out _),
            "The gain was measured up to the newest value instead of between the minima of the first and the last part.");
        Require(Grows(Window(20, i => 4000 + 500 * (uint)(i / 4)), handles, true, out _, out _) && !Grows(Window(20, i => 4000 + 499 * (uint)(i / 4)), handles, true, out _, out _)
            && Grows(Window(20, i => 4000 + 499 * (uint)(i / 4)), handles, false, out _, out _) && !Grows(Window(20, i => 4000 + 249 * (uint)(i / 4)), handles, false, out _, out _),
            "Half of the first minimum was not required of a new report, or was still required of a series that is reported already.");
        var threads = Rule(LeakKind.Threads);
        Require(Grows(Window(20, i => 250 + 250 * (uint)(i / 4) / 4), threads, true, out from, out to) && from == 250 && to == 500
            && !Grows(Window(20, i => 249 + 250 * (uint)(i / 4) / 4), threads, true, out _, out _), "A counter under its floor was watched.");
        Require(!Grows(Window(60, i => 2000 + 400 * (uint)(i % 10)), handles, true, out _, out _)
            && !Grows(Window(60, i => 2000 + (uint)(i % 10) * (100 + 10 * (uint)i)), handles, true, out _, out _), "A saw-tooth was taken for growth.");
        Require(!Grows(Window(40, i => i < 30 ? 1500 + 100 * (uint)i : 1500), handles, true, out _, out _), "Growth that fell back was reported.");
        Require(!Grows(Window(40, i => i == 20 ? 1500u : 1000 + 100 * (uint)i), handles, true, out _, out _), "A window whose minima fell on the way was taken for growth.");
        Require(!Grows(Window(40, i => i < 8 ? 1000u : 3000), handles, true, out _, out _) && !Grows(Window(40, i => i < 20 ? 1000u : 3000), handles, true, out _, out _),
            "A single jump passed for a straight line.");
        Require(!Grows(Window(19, i => 1500 + 500 * (uint)i), handles, true, out _, out _) && Grows(Window(20, i => 1500 + 500 * (uint)i), handles, true, out _, out _),
            "A window shorter than ten minutes was judged, or one of ten minutes was not.");
        var gdi = Rule(LeakKind.GdiObjects);
        Require(Grows(Window(40, i => i % 5 == 2 ? Gap : 1000 + 100 * (uint)i), gdi, true, out from, out to) && from == 1000 && to == 4900
            && !Grows(Window(40, i => i % 5 == 2 || i == 1 ? Gap : 1000 + 100 * (uint)i), gdi, true, out _, out _)
            && !Grows(Window(40, i => i >= 32 ? Gap : 1000 + 100 * (uint)i), gdi, true, out _, out _)
            && !Grows(Window(40, _ => Gap), gdi, true, out _, out _),
            "Gaps in a fifth of the samples stopped the judgement, more of them did not, or a part without any value was judged.");

        static ProcessKey Key(uint pid, ulong created) => new(new(1, 2), pid, GenerationKind.CreationTime, created);
        static LeakReading Reading(uint pid, ulong created, string name, uint handles = 100, uint parent = 0, uint cpu = 0, uint session = 1)
            => new(Key(pid, created), name, parent, created, session, handles, 1000, 10, 0, 0, cpu);
        var unresolved = new List<ProcessKey>();
        void Step(LeakWatch target, long time, params LeakReading[] readings)
        {
            target.Sample(time, readings);
            target.Unresolved(unresolved);
            foreach (var key in unresolved) target.SetPath(key, null);
        }
        static bool Never(string? path, string name) => false;

        var watch = new LeakWatch(DefaultPeriodSeconds, Never);
        var leaky = Key(4100, 1000);
        for (int i = 0; i < 19; ++i) Step(watch, start + i * period, Reading(4100, 1000, "leaky.exe", 1500 + 500 * (uint)i));
        Require(watch.Shown(leaky) is null && watch.Samples(leaky) == 19, "A process was judged before ten minutes of samples.");
        Step(watch, start + 19 * period, Reading(4100, 1000, "leaky.exe", 11000));
        Require(watch.Shown(leaky) == new LeakReport(LeakKind.Handles, 1500, 11000, 19 * DefaultPeriodSeconds),
            "Steady growth was not reported after ten minutes with its first minimum, its newest value and its time.");
        Step(watch, start + 20 * period, Reading(4100, 1000, "leaky.exe", 1500));
        Require(watch.Shown(leaky) is null, "A process whose handles fell back stayed reported.");

        var reused = new LeakWatch(DefaultPeriodSeconds, Never);
        for (int i = 0; i < 30; ++i) Step(reused, start + i * period, Reading(4200, 1000, "restart.exe", 2000 + 200 * (uint)i));
        Require(reused.Shown(Key(4200, 1000)) is not null, "The fixture of the restarted process was not reported before its restart.");
        Step(reused, start + 30 * period, Reading(4200, 2000, "restart.exe", 8000));
        Require(reused.Count == 1 && reused.Shown(Key(4200, 1000)) is null && reused.Shown(Key(4200, 2000)) is null && reused.Samples(Key(4200, 2000)) == 1,
            "A process restarted under the same PID inherited the series of the old one.");

        var jump = new LeakWatch(DefaultPeriodSeconds, Never);
        Step(jump, start, Reading(4300, 1000, "jump.exe", HandleAtOnce), Reading(4301, 1001, "jump.exe", HandleAtOnce + 1), Reading(4302, 0, "unknown.exe", HandleAtOnce + 1));
        Require(jump.Shown(Key(4300, 1000)) is null && jump.Shown(Key(4301, 1001)) == new LeakReport(LeakKind.Handles, 0, HandleAtOnce + 1, 0, true)
            && jump.Count == 2, "More than 100 000 handles were not reported at once, exactly 100 000 were, or a process without a verified lifetime was watched.");

        foreach (var kind in new[] { LeakKind.Handles, LeakKind.PrivateMemory, LeakKind.Threads, LeakKind.GdiObjects, LeakKind.UserObjects }) {
            var rule = Rule(kind);
            var counters = new LeakWatch(DefaultPeriodSeconds, Never);
            for (int i = 0; i < 30; ++i) {
                uint value = rule.Floor + rule.Gain / 5 * (uint)i;
                var quiet = Reading(4350, 1000, "counter.exe");
                Step(counters, start + i * period, kind switch {
                    LeakKind.Handles => quiet with { Handles = value }, LeakKind.PrivateMemory => quiet with { PrivateKiB = value },
                    LeakKind.Threads => quiet with { Threads = value }, LeakKind.GdiObjects => quiet with { Gdi = value }, _ => quiet with { User = value }
                });
            }
            ulong unit = kind == LeakKind.PrivateMemory ? 1024UL : 1;
            Require(counters.Shown(Key(4350, 1000)) == new LeakReport(kind, rule.Floor * unit, (rule.Floor + rule.Gain / 5 * 29) * unit, 29 * DefaultPeriodSeconds),
                "A growing counter was not reported under its own name, or memory not in bytes: " + kind);
        }
        var both = new LeakWatch(DefaultPeriodSeconds, Never);
        for (int i = 0; i < 30; ++i) Step(both, start + i * period, Reading(4360, 1000, "both.exe", 1000 + 200 * (uint)i) with { Threads = 500 + 50 * (uint)i });
        Require(both.Shown(Key(4360, 1000)) is { Kind: LeakKind.Handles }, "The first of two growing counters did not name the report.");

        LeakReport? Children(uint first, uint last)
        {
            var family = new LeakWatch(DefaultPeriodSeconds, Never);
            uint[] steps = [first, 8, 10, 13, last];
            for (int i = 0; i < 25; ++i) {
                // The last one names the parent PID but is older than the parent, so it is the child of an earlier owner of that PID.
                var readings = new List<LeakReading> { Reading(4400, 1000, "parent.exe"), Reading(5999, 500, "elder.exe", parent: 4400) };
                for (uint child = 0; child < steps[i / 5]; ++child) readings.Add(Reading(5000 + child, 2000 + child, "child.exe", parent: 4400));
                Step(family, start + i * period, [.. readings]);
            }
            return family.Shown(Key(4400, 1000));
        }
        Require(Children(5, 15) == new LeakReport(LeakKind.Children, 5, 15, 24 * DefaultPeriodSeconds) && Children(5, 14) is null && Children(6, 15) is null && Children(4, 14) is null,
            "Piled-up children were not reported at 15 children with a gain of 10, or were reported just under either limit.");

        LeakReport? Orphans(int instances, uint cpuGain, int samples = OrphanIdleSamples + 1, ulong parentCreated = 0, bool oneSession = true, uint cpuBase = 50)
        {
            var lost = new LeakWatch(DefaultPeriodSeconds, Never);
            for (int i = 0; i < samples; ++i) {
                var readings = new List<LeakReading>();
                if (parentCreated != 0) readings.Add(Reading(4500, parentCreated, "launcher.exe", cpu: 1000 * (uint)i));
                for (uint worker = 0; worker < instances; ++worker)
                    readings.Add(Reading(6000 + worker, 1000 + worker, worker % 2 == 0 ? "worker.exe" : "WORKER.EXE", parent: 4500,
                        cpu: unchecked(cpuBase + (i == samples - 1 ? cpuGain : 0)), session: oneSession ? 1 : worker));
                Step(lost, start + i * period, [.. readings]);
            }
            return lost.Shown(Key(6000, 1000));
        }
        var orphan = new LeakReport(LeakKind.Orphan, 0, 5, OrphanIdleSamples * DefaultPeriodSeconds);
        Require(Orphans(5, 600) == orphan && Orphans(4, 600) is null && Orphans(5, 601) is null && Orphans(5, 0, samples: OrphanIdleSamples) is null
            && Orphans(7, 0) == orphan with { To = 7 }, "Orphans were not reported at five idle instances after ten minutes, or were reported just under a limit.");
        Require(Orphans(5, 0, parentCreated: 500) is null && Orphans(5, 0, parentCreated: 5000) == orphan && Orphans(5, 0, oneSession: false) is null
            && Orphans(5, 100, cpuBase: Gap - 10) == orphan,
            "A living parent, a PID reused by a younger process, separate sessions or a wrapped CPU counter were judged wrongly.");

        var mutes = new LeakMuteTable();
        var muted = new LeakWatch(DefaultPeriodSeconds, mutes.Contains);
        ProcessKey one = Key(4600, 1000), two = Key(4601, 1001), other = Key(4602, 1002);
        muted.Sample(start, [Reading(4600, 1000, "noisy.exe", 200_000), Reading(4601, 1001, "noisy.exe", 200_000), Reading(4602, 1002, "other.exe", 200_000)]);
        muted.Unresolved(unresolved);
        Require(unresolved.Count == 3 && muted.Shown(one) is null && muted.Shown(other) is null, "A report was shown before the image path of its program was resolved.");
        muted.SetPath(one, @"Q:\Fixture\One\noisy.exe"); muted.SetPath(two, @"Q:\Fixture\Two\noisy.exe"); muted.SetPath(other, null);
        muted.Unresolved(unresolved);
        Require(unresolved.Count == 0 && muted.Shown(one) is not null && muted.Shown(two) is not null && muted.Shown(other) is not null
            && muted.Program(one) is (@"Q:\Fixture\One\noisy.exe", "noisy.exe") && muted.Program(other) is (null, "other.exe") && muted.Program(leaky) is null,
            "A resolved report was not shown, or the program of a process is not its image path and file name.");
        Require(mutes.Add(@"q:\fixture\one\NOISY.exe", "noisy.exe") == saved && muted.Shown(one) is null && muted.Shown(two) is not null && muted.Shown(other) is not null,
            "A program muted by its path was still reported, or the same file name in another folder was muted with it.");
        Require(mutes.Add(null, "OTHER.EXE") == saved && muted.Shown(other) is null && muted.Shown(two) is not null && mutes.Count == 2
            && mutes.Add(@"Q:\Fixture\One\noisy.exe", "noisy.exe") == saved && mutes.Count == 2, "A program without a known path was not muted by its name, or a repeated mute was stored twice.");

        var byName = new LeakMuteTable();
        Require(byName.Add(null, "noisy.exe") == saved && byName.Contains(@"Q:\Fixture\Two\noisy.exe", "NOISY.exe") && !byName.Contains(@"Q:\Fixture\Two\noisy.exe", "other.exe"),
            "A file name muted while its path was unknown does not cover the program once the path is read.");

        string text = mutes.Serialize();
        var loaded = LeakMuteTable.Parse(text.Split(Environment.NewLine));
        Require(loaded.Count == 2 && loaded.Serialize() == text && loaded.Contains(@"Q:\FIXTURE\ONE\noisy.exe", "x.exe") && loaded.Contains(null, "other.exe")
            && !loaded.Contains(@"Q:\Fixture\Two\noisy.exe", "noisy.exe") && text.Split(Environment.NewLine).Length == 3, "The muted programs did not survive a round trip.");
        var parsed = LeakMuteTable.Parse(["", "garbage", "path", "path\t", "name\t", "exe\tx.exe", "name\ta\tb", "PATH\tQ:\\x.exe", "name\tkept.exe",
            "path\t" + new string('p', LeakMuteTable.MaxLength + 1), "name\tKEPT.exe"]);
        Require(parsed.Count == 1 && parsed.Contains(null, "Kept.EXE"), "Damaged lines of the mute file were not skipped.");
        var crowded = LeakMuteTable.Parse(Enumerable.Range(0, LeakMuteTable.MaxEntries + 20).Select(index => "name\tp" + index.ToString(CultureInfo.InvariantCulture) + ".exe"));
        Require(crowded.Count == LeakMuteTable.MaxEntries && crowded.Add(null, "new.exe") == full && crowded.Add(null, "P0.exe") == saved && crowded.Count == LeakMuteTable.MaxEntries,
            "The limit of muted programs was not kept, or refused a program that is muted already.");
        var deep = new LeakMuteTable();
        Require(deep.Add(null, "") == failed && deep.Add(null, "a\nb.exe") == failed && deep.Add("", "") == failed && deep.Count == 0
            && deep.Add(@"Q:\" + new string('d', LeakMuteTable.MaxLength), "deep.exe") == saved && deep.Contains(null, "deep.exe"),
            "A program without a storable name was muted, or a path too long to store did not fall back to the file name.");
        var kept = new LeakMuteTable();
        Require(LeakMutes.Store(kept, null, "a.exe", _ => false) == failed && kept.Count == 0 && LeakMutes.Store(kept, null, "a.exe", _ => true) == saved && kept.Count == 1
            && LeakMutes.Store(kept, null, "A.EXE", _ => false) == saved && kept.Count == 1 && LeakMutes.Store(kept, @"Q:\Fixture\b.exe", "b.exe", _ => false) == failed
            && !kept.Contains(@"Q:\Fixture\b.exe", "b.exe"), "A mute that could not be written stayed in force.");

        var slept = new LeakWatch(DefaultPeriodSeconds, Never);
        var sleeper = Key(4700, 1000);
        for (int i = 0; i < 30; ++i) Step(slept, start + i * period, Reading(4700, 1000, "sleeper.exe", 2000 + 300 * (uint)i));
        Require(slept.Shown(sleeper) is not null && slept.Missed(start + 40 * period) == 10, "The fixture of the sleeping computer was not reported before the break.");
        Step(slept, start + 40 * period, Reading(4700, 1000, "sleeper.exe", 14000));
        Require(slept.Samples(sleeper) == 41 && slept.Shown(sleeper) is null, "Periods without a sample were not kept as gaps, or a window with too many of them was judged.");
        for (int i = 41; i < 60; ++i) Step(slept, start + i * period, Reading(4700, 1000, "sleeper.exe", 2000 + 300 * (uint)i));
        Require(slept.Samples(sleeper) == 60 && slept.Shown(sleeper) is { Kind: LeakKind.Handles, From: 2000, To: 19700 }, "A window that filled up again after a break was not judged.");
        Step(slept, start + 180 * period, Reading(4700, 1000, "sleeper.exe", 60000));
        Require(slept.Samples(sleeper) == 1 && slept.Shown(sleeper) is null, "A break as long as the window did not start the series over.");
        Step(slept, start + 181 * period, Reading(4700, 1000, "sleeper.exe", 60300));
        Step(slept, start, Reading(4700, 1000, "sleeper.exe", 60600));
        Require(slept.Samples(sleeper) == 1, "A clock that stepped back kept the old series.");

        var paced = new LeakWatch(DefaultPeriodSeconds, Never);
        Require(!paced.Due(start) && !paced.Due(start + period - 1) && paced.Count == 0 && paced.Due(start + period) && paced.Missed(start + period) == 0
            && paced.Missed(start + 3 * period) == 2, "The first frame was due for a sample, which would slow the start down, or the next one was not due a period later.");
        paced.Sample(start + period + period / 2, [Reading(4800, 1000, "paced.exe")]);
        Require(paced.Count == 1 && !paced.Due(start + 2 * period - 1) && paced.Due(start + 2 * period) && !paced.Due(start) && !paced.Due(start + period - 1)
            && paced.Count == 0, "A sample taken late moved the pace of the next ones, or a clock that stepped back did not start over.");

        var crowd = new LeakWatch(DefaultPeriodSeconds, Never);
        crowd.Sample(start, Enumerable.Range(0, 300).Select(index => Reading(7000 + (uint)index, 1000 + (ulong)index, "crowd.exe")).ToArray());
        Require(crowd.Count == 300, "A running process got no series.");
        for (int i = 1; i < 400; ++i) crowd.Sample(start + i * period, [Reading(7000, 1000, "crowd.exe")]);
        Require(crowd.Count == 1 && crowd.Samples(Key(7000, 1000)) == WindowSamples, "Series of ended processes were kept, or a series outgrew the window.");

        var slow = new LeakWatch(DefaultPeriodSeconds, Never);
        bool marked = false, lost = false;
        // Five hours at 1500 handles an hour: reported within the first hour, and still when the process has outgrown the relative gain.
        for (int i = 0; i < 600; ++i) {
            Step(slow, start + i * period, Reading(4900, 1000, "slow.exe", 500 + (uint)(i * 25 / 2)));
            bool shown = slow.Shown(Key(4900, 1000)) is not null;
            lost |= marked && !shown; marked |= shown;
        }
        Require(marked && !lost && !Grows(Window(120, i => 6500 + (uint)(i * 25 / 2)), handles, true, out _, out _),
            "A leak that kept its pace lost its mark, or the fixture would have been reported anew at its final size.");

        int started = 0;
        var source = new TaskCompletionSource<string>();
        var read = new LeakRead<string>(_ => { ++started; return source.Task; });
        Require(!read.Take(out _) && !read.Start([]) && read.Start([leaky]) && !read.Start([leaky]) && started == 1 && read.Busy && !read.Take(out _),
            "A background read was taken before it ended, started without anything to read, or started beside a running one.");
        source.SetResult("done");
        Require(read.Busy && read.Take(out string? result) && result == "done" && !read.Busy && !read.Take(out _), "A finished background read was not taken exactly once.");
        source = new TaskCompletionSource<string>();
        Require(read.Start([leaky]) && started == 2, "A background read did not start after the last one was taken.");
        source.SetException(new InvalidOperationException("fixture"));
        Require(read.Take(out result) && result is null && !read.Busy, "A failed background read was not given up.");

        var sentences = Enum.GetValues<LeakKind>().Select(kind => new LeakReport(kind, 1200, 5400, 2700)).ToArray();
        Require(sentences.Select(report => report.Text).Distinct(StringComparer.Ordinal).Count() == sentences.Length
            && sentences.All(report => report.Text.Contains(Loc.F("{0} min", 45), StringComparison.Ordinal) && report.Sign.Length > 0)
            && sentences.Where(report => report.Kind is not (LeakKind.PrivateMemory or LeakKind.Orphan)).All(report =>
                report.Text.Contains(1200.ToString("N0", Loc.Culture), StringComparison.Ordinal) && report.Text.Contains(5400.ToString("N0", Loc.Culture), StringComparison.Ordinal))
            && sentences[(int)LeakKind.PrivateMemory].Text.Contains(Display.Bytes(1200), StringComparison.Ordinal)
            && sentences[(int)LeakKind.PrivateMemory].Text.Contains(Display.Bytes(5400), StringComparison.Ordinal),
            "A report does not say what grows, from how much to how much and over what time.");
        Require(new LeakReport(LeakKind.Handles, 0, 123_456, 0, true).Text == Loc.F("Popisovačů je {0}, víc než {1}.", 123_456.ToString("N0", Loc.Culture), HandleAtOnce.ToString("N0", Loc.Culture))
            && new LeakReport(LeakKind.Orphan, 0, 7, 600).Text == Loc.F("Nadřazený proces skončil, {0} bez aktivity, stejných procesů je {1}.", Loc.F("{0} min", 10), "7")
            && new LeakReport(LeakKind.Threads, 500, 900, 40).Text.Contains(Loc.F("{0} s", 40), StringComparison.Ordinal)
            && new LeakReport(LeakKind.Handles, 1, 2, 570).Text.Contains(Loc.F("{0} min", 10), StringComparison.Ordinal)
            && new LeakReport(LeakKind.Orphan, 0, 5, 600).Sign == Loc.T(" · osiřelý") && new LeakReport(LeakKind.Children, 5, 15, 600).Sign == Loc.T(" · roste"),
            "The sentence of a report at once, of an orphan or of a short window is wrong, or a report has the wrong sign.");
        Require(MutedText(0) == Loc.T("Žádný program není vyřazený.") && MutedText(1) == string.Format(Loc.Culture, Loc.T("{0} program se nehlásí."), 1)
            && MutedText(500).Contains("500", StringComparison.Ordinal), "The settings row does not count the muted programs.");

        MonitorModel.CheckLeaks();
    }
}

/// <summary>
/// The sampled history of every running process and the reports it gives. It asks the system nothing: values come in as
/// <see cref="LeakReading"/>s and the time as a parameter. Memory is bounded: one ring of <see cref="ProcessLeaks.WindowSamples"/>
/// samples of seven counters per running process, 3360 bytes, dropped with the first sample the process is missing from.
/// <paramref name="muted"/> answers whether the user took a program, given by its image path and its file name, out of the reports.
/// UI thread only.
/// </summary>
internal sealed class LeakWatch(int periodSeconds, Func<string?, string, bool> muted)
{
    // The first six series are the growth counters in the order of LeakKind.
    private const int Handles = 0, Private = 1, Children = 5, Cpu = 6, Series = 7, Capacity = ProcessLeaks.WindowSamples;
    private const uint Gap = ProcessLeaks.Gap;

    private sealed class Entry
    {
        private readonly uint[] values = new uint[Series * Capacity];
        private int first;
        internal int Count { get; private set; }
        internal string Name = "";
        /// <summary>Resolved image path; null while it is not read and when it cannot be read, which <see cref="PathKnown"/> tells apart.</summary>
        internal string? Path;
        internal bool PathKnown, Seen;
        /// <summary>
        /// One bit per growth counter that the last judgement found growing. Such a series only has to keep its absolute gain,
        /// so a leak does not lose its mark once the process is large. A judgement that fails clears the bit, and it goes with
        /// the entry when the process ends, the reports are switched off or a break outlasts the window.
        /// </summary>
        internal byte Growing;
        internal LeakReport? Report;

        internal uint At(int series, int index) => values[series * Capacity + (first + index) % Capacity];
        internal uint Newest(int series) => Count == 0 ? Gap : At(series, Count - 1);

        internal void Push(ReadOnlySpan<uint> sample)
        {
            int slot = (first + Count) % Capacity;
            if (Count < Capacity) ++Count; else first = (first + 1) % Capacity;
            for (int series = 0; series < Series; ++series) values[series * Capacity + slot] = sample[series];
        }
    }

    private sealed class GroupComparer : IEqualityComparer<(string Name, uint Session)>
    {
        public bool Equals((string Name, uint Session) left, (string Name, uint Session) right) =>
            left.Session == right.Session && string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Name, uint Session) group) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(group.Name), group.Session);
    }

    private readonly Dictionary<ProcessKey, Entry> entries = [];
    private readonly int seconds = periodSeconds;
    private readonly long period = periodSeconds * 1_000_000_000L;
    // A thousandth of a second of processor time is one millisecond, so the share times the seconds gives milliseconds.
    private readonly uint idleCpuMs = (uint)(ProcessLeaks.OrphanIdleSamples * periodSeconds * ProcessLeaks.OrphanCpuPerMille);
    private readonly uint[] window = new uint[Capacity];
    private readonly Dictionary<uint, int> byPid = [];
    private readonly Dictionary<(string Name, uint Session), int> groups = new(new GroupComparer());
    private readonly List<(Entry Entry, (string Name, uint Session) Group)> idle = [];
    private readonly List<ProcessKey> gone = [];
    private int[] children = [];
    private bool[] orphaned = [];
    private long nextAt, lastAt;

    /// <summary>Processes with a series.</summary>
    internal int Count => entries.Count;
    /// <summary>Samples kept for one process, gaps included.</summary>
    internal int Samples(ProcessKey key) => entries.TryGetValue(key, out var entry) ? entry.Count : 0;

    /// <summary>Forgets every series and the pace of the samples.</summary>
    internal void Clear() { entries.Clear(); nextAt = lastAt = 0; }

    /// <summary>
    /// True when a sample is due at <paramref name="time"/>. The first frame only starts the clock, so nothing is sampled
    /// or read while the application starts; a clock that stepped back starts over.
    /// </summary>
    internal bool Due(long time)
    {
        if (nextAt == 0 || time < lastAt) { Clear(); nextAt = time + period; }
        lastAt = time;
        return time >= nextAt;
    }

    /// <summary>Whole periods that passed without a sample before <paramref name="time"/>, at most the length of the window.</summary>
    internal int Missed(long time) => nextAt == 0 || time < nextAt ? 0 : (int)Math.Min((time - nextAt) / period, Capacity);

    /// <summary>Takes one sample of all running processes and judges every series. Periods that passed without a sample are gaps.</summary>
    internal void Sample(long time, ReadOnlySpan<LeakReading> readings)
    {
        if (nextAt == 0 || time < lastAt) { Clear(); nextAt = time; }
        int missed = Missed(time);
        // After a break as long as the window nothing stored is inside it any more.
        if (missed >= Capacity) { entries.Clear(); missed = 0; nextAt = time; }
        nextAt = time < nextAt ? time + period : nextAt + (missed + 1) * period;
        lastAt = time;

        Span<uint> sample = stackalloc uint[Series];
        sample.Fill(Gap);
        foreach (var entry in entries.Values) {
            entry.Seen = false;
            for (int i = 0; i < missed; ++i) entry.Push(sample);
        }

        if (children.Length < readings.Length) { children = new int[readings.Length + 64]; orphaned = new bool[children.Length]; }
        byPid.Clear();
        for (int i = 0; i < readings.Length; ++i) {
            children[i] = 0; orphaned[i] = false;
            // Two rows with one PID cannot both be the parent somebody names.
            if (!byPid.TryAdd(readings[i].Key.Pid, i)) byPid[readings[i].Key.Pid] = -1;
        }
        for (int i = 0; i < readings.Length; ++i) {
            ref readonly var reading = ref readings[i];
            if (reading.ParentPid == 0 || reading.Created == 0) continue;
            if (!byPid.TryGetValue(reading.ParentPid, out int parent)) { orphaned[i] = true; continue; }
            if (parent < 0 || parent == i || readings[parent].Created == 0) continue;
            // A process that holds the parent's PID but started later is a new owner of that PID: the parent itself is gone.
            if (readings[parent].Created <= reading.Created) ++children[parent]; else orphaned[i] = true;
        }

        idle.Clear(); groups.Clear();
        for (int i = 0; i < readings.Length; ++i) {
            ref readonly var reading = ref readings[i];
            if (reading.Created == 0) continue;
            if (!entries.TryGetValue(reading.Key, out var entry)) entries.Add(reading.Key, entry = new Entry());
            entry.Seen = true; entry.Name = reading.Name;
            sample[0] = reading.Handles; sample[1] = reading.PrivateKiB; sample[2] = reading.Threads; sample[3] = reading.Gdi; sample[4] = reading.User;
            sample[Children] = (uint)children[i]; sample[Cpu] = reading.CpuMs;
            entry.Push(sample);
            entry.Report = Judge(entry);
            if (!orphaned[i] || !Idle(entry)) continue;
            var group = (reading.Name, reading.Session);
            idle.Add((entry, group)); groups[group] = groups.GetValueOrDefault(group) + 1;
        }
        foreach (var (entry, group) in idle)
            if (entry.Report is null && groups[group] >= ProcessLeaks.OrphanInstances)
                entry.Report = new(LeakKind.Orphan, 0, (ulong)groups[group], ProcessLeaks.OrphanIdleSamples * seconds);

        gone.Clear();
        foreach (var (key, entry) in entries) if (!entry.Seen) gone.Add(key);
        foreach (var key in gone) entries.Remove(key);
    }

    /// <summary>The first growth counter of the process that grows, or its handles when they are past the limit that needs no window.</summary>
    private LeakReport? Judge(Entry entry)
    {
        LeakReport? report = null;
        for (int series = Handles; series <= Children; ++series) {
            var rule = ProcessLeaks.Rule((LeakKind)series);
            byte bit = (byte)(1 << series);
            uint newest = entry.Newest(series), from = 0, to = 0;
            bool grows = false;
            // The newest value is never below the minimum of the last part, so one under the floor settles it without the window.
            if (entry.Count >= ProcessLeaks.MinimumSamples && (newest == Gap || newest >= rule.Floor)) {
                for (int i = 0; i < entry.Count; ++i) window[i] = entry.At(series, i);
                grows = ProcessLeaks.Grows(window.AsSpan(0, entry.Count), rule, rule.Relative && (entry.Growing & bit) == 0, out from, out to);
            }
            if (grows) entry.Growing |= bit; else entry.Growing &= (byte)~bit;
            if (report is not null) continue;
            ulong unit = series == Private ? 1024UL : 1;
            if (grows) report = new((LeakKind)series, from * unit, to * unit, (entry.Count - 1) * seconds);
            else if (series == Handles && newest != Gap && newest > ProcessLeaks.HandleAtOnce) report = new(LeakKind.Handles, 0, newest, 0, true);
        }
        return report;
    }

    /// <summary>True when the process used next to no processor time over the last <see cref="ProcessLeaks.OrphanIdleSamples"/> periods.</summary>
    private bool Idle(Entry entry)
    {
        if (entry.Count <= ProcessLeaks.OrphanIdleSamples) return false;
        uint now = entry.At(Cpu, entry.Count - 1), before = entry.At(Cpu, entry.Count - 1 - ProcessLeaks.OrphanIdleSamples);
        // The counter is the processor time in milliseconds cut to 32 bits, so the difference is taken with the wrap.
        return now != Gap && before != Gap && unchecked(now - before) <= idleCpuMs;
    }

    /// <summary>The report to show for a process: none while its program is not known yet and none for a muted program.</summary>
    internal LeakReport? Shown(ProcessKey key) =>
        entries.TryGetValue(key, out var entry) && entry.Report is { } report && entry.PathKnown && !muted(entry.Path, entry.Name) ? report : null;

    /// <summary>Fills <paramref name="keys"/> with the reported processes whose image path was not asked for yet.</summary>
    internal void Unresolved(List<ProcessKey> keys)
    {
        keys.Clear();
        foreach (var (key, entry) in entries) if (entry.Report is not null && !entry.PathKnown) keys.Add(key);
    }

    /// <summary>Stores the image path read for a process; null means it cannot be read, and never replaces a path that was.</summary>
    internal void SetPath(ProcessKey key, string? path)
    {
        if (!entries.TryGetValue(key, out var entry)) return;
        entry.Path = path ?? entry.Path; entry.PathKnown = true;
    }

    /// <summary>What a mute of this process stores: its image path, when one was read, and its file name.</summary>
    internal (string? Path, string Name)? Program(ProcessKey key) => entries.TryGetValue(key, out var entry) ? (entry.Path, entry.Name) : null;
}

/// <summary>
/// One background read at a time. The UI thread starts it and takes the result once it is there; it never waits for it,
/// and no second read starts while one runs or waits to be taken.
/// </summary>
internal sealed class LeakRead<T>(Func<ProcessKey[], Task<T>> start) where T : class
{
    private Task<T>? running;

    /// <summary>True from the start of a read until its result was taken.</summary>
    internal bool Busy => running is not null;

    /// <summary>Starts a read; false when there is nothing to read or the last read is not taken yet.</summary>
    internal bool Start(ProcessKey[] keys)
    {
        if (running is not null || keys.Length == 0) return false;
        running = start(keys);
        return true;
    }

    /// <summary>True once for each read that ended; <paramref name="result"/> is null when it failed.</summary>
    internal bool Take(out T? result)
    {
        result = null;
        if (running is not { IsCompleted: true } ended) return false;
        running = null;
        if (ended.IsCompletedSuccessfully) result = ended.Result; else _ = ended.Exception;
        return true;
    }
}

internal enum LeakMuteSave { Saved, Full, Failed }

/// <summary>The programs taken out of the reports: full image paths, and file names for programs whose path could not be read.</summary>
internal sealed class LeakMuteTable
{
    internal const int MaxEntries = 500, MaxLength = 2048;
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase), names = new(StringComparer.OrdinalIgnoreCase);

    internal int Count => paths.Count + names.Count;

    /// <summary>True for a process whose image path is muted, or whose file name is: a name stands for every program of that name.</summary>
    internal bool Contains(string? path, string name) => path is not null && paths.Contains(path) || names.Contains(name);

    private static bool Storable(string text)
    {
        if (text.Length is 0 or > MaxLength) return false;
        foreach (char letter in text) if (char.IsControl(letter)) return false;
        return true;
    }

    /// <summary>Mutes a program by its path, or by its name when the path is unknown or too long to store.</summary>
    internal LeakMuteSave Add(string? path, string name)
    {
        bool byPath = path is not null && Storable(path);
        if (!byPath && !Storable(name)) return LeakMuteSave.Failed;
        var set = byPath ? paths : names;
        string value = byPath ? path! : name;
        if (set.Contains(value)) return LeakMuteSave.Saved;
        if (Count >= MaxEntries) return LeakMuteSave.Full;
        set.Add(value);
        return LeakMuteSave.Saved;
    }

    /// <summary>Takes back what <see cref="Add"/> stored for the same program.</summary>
    internal void Remove(string? path, string name)
    {
        if (path is not null && Storable(path)) paths.Remove(path); else names.Remove(name);
    }

    /// <summary>Reads the lines of a mute file: "path" or "name", a tab and the value. Other lines and entries past the limits are skipped.</summary>
    internal static LeakMuteTable Parse(IEnumerable<string> lines)
    {
        var table = new LeakMuteTable();
        foreach (string line in lines) {
            if (table.Count >= MaxEntries) break;
            int split = line.IndexOf('\t');
            if (split <= 0) continue;
            string value = line[(split + 1)..];
            if (!Storable(value)) continue;
            switch (line[..split]) {
                case "path": table.paths.Add(value); break;
                case "name": table.names.Add(value); break;
            }
        }
        return table;
    }

    internal string Serialize()
    {
        var text = new System.Text.StringBuilder();
        foreach (string path in paths.Order(StringComparer.Ordinal)) text.Append("path\t").Append(path).Append(Environment.NewLine);
        foreach (string name in names.Order(StringComparer.Ordinal)) text.Append("name\t").Append(name).Append(Environment.NewLine);
        return text.ToString();
    }
}

/// <summary>
/// The user's list of programs that are not reported, one per line in leaks.txt beside the session file. Like the session,
/// QA and diagnostic launches neither read nor write the file. UI thread only.
/// </summary>
internal static class LeakMutes
{
    // More than the limits of the table can produce; a larger file is not one this application wrote.
    private const long MaxFileBytes = 4 * 1024 * 1024;
    private static string FilePath => Path.Combine(SessionState.Folder, "leaks.txt");
    private static LeakMuteTable? table;
    private static bool unreadable;

    /// <summary>Grows with every change of the list, so the model notices one without an event.</summary>
    internal static int Revision { get; private set; }

    private static LeakMuteTable Table => table ??= Load();

    private static LeakMuteTable Load()
    {
        if (!SessionState.Enabled) return new();
        try {
            var info = new FileInfo(FilePath);
            if (!info.Exists) return new();
            if (info.Length <= MaxFileBytes) return LeakMuteTable.Parse(File.ReadAllLines(info.FullName));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        // Saving now would replace a list that only could not be read this time.
        unreadable = true;
        return new();
    }

    internal static int Count => Table.Count;
    /// <summary>The lines of the list as they are in the file.</summary>
    internal static string Text => Table.Serialize();
    internal static bool Contains(string? path, string name) => Table.Contains(path, name);

    /// <summary>Mutes a program and saves the list at once.</summary>
    internal static LeakMuteSave Add(string? path, string name)
    {
        var current = Table;
        // The file may only have been held by another program at the first read.
        if (unreadable) { unreadable = false; table = current = Load(); }
        if (unreadable) return LeakMuteSave.Failed;
        var result = Store(current, path, name, text => !SessionState.Enabled || SettingsFile.Write(FilePath, text));
        if (result == LeakMuteSave.Saved) ++Revision;
        return result;
    }

    /// <summary>Puts one program into a table and saves it; a mute that could not be saved is taken back, so the next start shows what this one does.</summary>
    internal static LeakMuteSave Store(LeakMuteTable target, string? path, string name, Func<string, bool> save)
    {
        int before = target.Count;
        var result = target.Add(path, name);
        if (result != LeakMuteSave.Saved || target.Count == before || save(target.Serialize())) return result;
        target.Remove(path, name);
        return LeakMuteSave.Failed;
    }

    /// <summary>Replaces the list with another one that was read from a file's lines; false when the file could not be written, and the list then stays as it was.</summary>
    internal static bool Replace(LeakMuteTable next)
    {
        if (SessionState.Enabled && !SettingsFile.Write(FilePath, next.Serialize())) return false;
        table = next; unreadable = false; ++Revision;
        return true;
    }

    /// <summary>Empties the list; false when the file could not be written, and the list then stays as it was.</summary>
    internal static bool Clear()
    {
        if (SessionState.Enabled && !SettingsFile.Write(FilePath, "")) return false;
        table = new(); unreadable = false; ++Revision;
        return true;
    }
}

public sealed partial class ProcessRow
{
    private string leakText = "";

    /// <summary>Why the leak watch marks this process; null for one it does not mark.</summary>
    internal LeakReport? Leak { get; private set; }
    /// <summary>The sign after the file name in the Name cell; an ended process has none.</summary>
    internal string LeakSign => Leak is { } report && !Ended ? report.Sign : "";
    /// <summary>The sentence the tooltip of the Name cell and the screen-reader name of the row end with.</summary>
    internal string LeakText => Ended ? "" : leakText;

    internal bool SetLeak(LeakReport? report, bool notify)
    {
        if (Leak == report) return false;
        Leak = report; leakText = report?.Text ?? "";
        if (notify) NotifyNameTexts();
        return true;
    }
}

public sealed partial class MonitorModel
{
    private readonly LeakWatch leaks = new(ProcessLeaks.PeriodSeconds, LeakMutes.Contains);
    private LeakRead<Dictionary<ProcessKey, ProcessQueries.GuiObjects>> leakGui = new(ProcessLeaks.StartGui);
    private LeakRead<(ProcessKey Key, string? Path)[]> leakPaths = new(ProcessLeaks.StartPaths);
    private readonly List<ProcessKey> leakKeys = [];
    private LeakReading[] leakReadings = [];
    private int leakMuteRevision;
    private bool leaksWatched;

    /// <summary>Processes the leak watch keeps a series for.</summary>
    internal int LeakSeries => leaks.Count;

    /// <summary>The image path, when it was read, and the file name a mute of this process stores; null for a process without a series.</summary>
    internal (string? Path, string Name)? LeakProgram(ProcessRow row) => leaks.Program(row.Key);

    /// <summary>Replaces the background reads, so a check can feed invented counts and paths.</summary>
    internal void UseLeakReads(Func<ProcessKey[], Task<Dictionary<ProcessKey, ProcessQueries.GuiObjects>>> gui, Func<ProcessKey[], Task<(ProcessKey Key, string? Path)[]>> paths)
    {
        leakGui = new(gui); leakPaths = new(paths);
    }

    /// <summary>
    /// Runs on every tick with the time of the newest process frame: takes a sample when one is due and puts the reports on
    /// the rows. Between samples it only looks whether a path read ended or the list of muted programs changed.
    /// </summary>
    internal void WatchProcessLeaks(long time)
    {
        if (!ProcessLeaks.Enabled) {
            // A read that ends while the reports are off belongs to no sample.
            leakGui.Take(out _); leakPaths.Take(out _);
            if (leaksWatched) { leaksWatched = false; leaks.Clear(); ShowProcessLeaks(); }
            return;
        }
        leaksWatched = true;
        bool changed = false;
        if (leakPaths.Take(out var resolved)) {
            if (resolved is not null) foreach (var (key, path) in resolved) leaks.SetPath(key, path);
            else {
                // A read that failed as a whole leaves its programs known by their file names.
                leaks.Unresolved(leakKeys);
                foreach (var key in leakKeys) leaks.SetPath(key, null);
            }
            changed = true;
        }
        if (leakMuteRevision != LeakMutes.Revision) { leakMuteRevision = LeakMutes.Revision; changed = true; }
        if (time > 0 && leaks.Due(time)) { SampleProcessLeaks(time); changed = true; }
        if (changed) ShowProcessLeaks();
    }

    private void SampleProcessLeaks(long time)
    {
        leakGui.Take(out var counts);
        // Counts read before a break in the sampling are older than the sample they would stand in.
        if (leaks.Missed(time) > 0) counts = null;
        bool reading = !leakGui.Busy;
        if (leakReadings.Length < processes.Count) leakReadings = new LeakReading[processes.Count + 64];
        int count = 0;
        leakKeys.Clear();
        foreach (var row in processes.Values) {
            // The idle process is no program, and a row without a verified lifetime could pass its series on to a reused PID.
            bool watched = row.Key.Pid != 0 && ProcessTree.HasVerifiedIdentity(row);
            uint gdi = ProcessLeaks.Gap, user = ProcessLeaks.Gap;
            if (watched && counts is not null && counts.TryGetValue(row.Key, out var objects)) { gdi = objects.Gdi; user = objects.User; }
            if (watched && reading) leakKeys.Add(row.Key);
            leakReadings[count++] = new(row.Key, row.Name, row.ParentPid, watched ? row.Created100ns : 0, row.ExtraKnown ? row.Extra.SessionId : uint.MaxValue,
                row.Handles, (uint)Math.Min(row.PrivateBytes >> 10, ProcessLeaks.Gap - 1), row.Threads, gdi, user, unchecked((uint)(row.CpuTime100ns / 10_000)));
        }
        leaks.Sample(time, leakReadings.AsSpan(0, count));
        Array.Clear(leakReadings, 0, count);
        if (reading) leakGui.Start([.. leakKeys]);
        leaks.Unresolved(leakKeys);
        // A path read that outlasts a whole period is given up: its programs are then known by their file names.
        if (leakKeys.Count > 0 && !leakPaths.Start([.. leakKeys])) foreach (var key in leakKeys) leaks.SetPath(key, null);
    }

    /// <summary>Puts the current reports on the rows; a row whose report did not change is left alone.</summary>
    internal void ShowProcessLeaks()
    {
        foreach (var row in processes.Values) row.SetLeak(leaks.Shown(row.Key), ProcessVisualUpdates);
    }

    /// <summary>The leak watch fed through a model with invented processes and invented background reads.</summary>
    internal static unsafe void CheckLeaks()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static ProcessInfo Named(uint pid, ulong generation, char* name, int length, uint handles)
        {
            var info = WinUiChecks.Process(pid, generation, 1);
            info.Name = new String16 { Data = name, Length = (uint)length }; info.Handles = handles;
            return info;
        }
        long step = ProcessLeaks.PeriodSeconds * 1_000_000_000L, time = 7_000 * step;
        bool enabled = ProcessLeaks.Enabled;
        try {
            ProcessLeaks.Enabled = true;
            using var model = new MonitorModel();
            uint painted = 2000;
            int guiReads = 0, pathReads = 0, samples = 0;
            ProcessKey[] asked = [];
            TaskCompletionSource<(ProcessKey Key, string? Path)[]> first = new(), second = new();
            // The path read in progress; without one a read ends at once and finds no path.
            TaskCompletionSource<(ProcessKey Key, string? Path)[]>? held = first;
            model.UseLeakReads(keys => {
                ++guiReads;
                var counts = new Dictionary<ProcessKey, ProcessQueries.GuiObjects>();
                foreach (var key in keys) if (key.Pid == 920004) counts[key] = new(painted, 10);
                return Task.FromResult(counts);
            }, keys => {
                ++pathReads; asked = keys;
                return held?.Task ?? Task.FromResult(Array.ConvertAll(keys, key => (key, (string?)null)));
            });
            ProcessRow Row(uint pid) => model.Processes.Single(row => row.Key.Pid == pid);
            fixed (char* jump = "jump.exe", calm = "calm.exe", paint = "paint.exe", late = "late.exe") {
                var steady = new[] { Named(920001, 1000, jump, 8, ProcessLeaks.HandleAtOnce + 1), Named(920002, 1001, calm, 8, ProcessLeaks.HandleAtOnce), Named(920004, 1003, paint, 9, 300) };
                WinUiChecks.ApplyProcesses(model, steady);
                model.WatchProcessLeaks(time); model.WatchProcessLeaks(time + step - 1);
                Require(guiReads == 0 && pathReads == 0 && model.LeakSeries == 0 && model.Processes.All(row => row.Leak is null),
                    "The first process frame was sampled or started a background read, which would slow the start down.");

                model.WatchProcessLeaks(time += step); ++samples;
                var jumper = Row(920001);
                Require(guiReads == 1 && pathReads == 1 && asked.Length == 1 && asked[0] == jumper.Key && jumper.Leak is null && model.LeakSeries == 3,
                    "A report was shown before the image path of its program was read, or the path was not asked for.");
                int notified = 0;
                jumper.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(ProcessRow.DisplayName) or nameof(ProcessRow.AccessibleName)) ++notified; };
                first.SetResult([(jumper.Key, @"Q:\Fixture\jump.exe")]);
                model.WatchProcessLeaks(time + 1);
                var atOnce = new LeakReport(LeakKind.Handles, 0, ProcessLeaks.HandleAtOnce + 1, 0, true);
                Require(jumper.Leak == atOnce && notified == 2 && Row(920002).Leak is null && Row(920004).Leak is null
                    && model.LeakProgram(jumper) is (@"Q:\Fixture\jump.exe", "jump.exe"), "A report did not reach its row once the path was read, or reached another row.");
                Require(jumper.LeakSign == Loc.T(" · roste") && jumper.DisplayName == "jump.exe" + atOnce.Sign && jumper.LabelText == "jump.exe" + atOnce.Sign
                    && jumper.CellText(0) == jumper.LabelText && jumper.AccessibleName == "jump.exe, PID 920001, " + atOnce.Text
                    && jumper.NameTip == jumper.Note + "\n" + atOnce.Text && jumper.StatusSuffix.Length == 0,
                    "The Name cell, its tooltip or the screen-reader name of a marked row does not carry the report.");

                // A second marked process whose path read never ends is shown under its file name one period later.
                held = second;
                var crowded = new[] { steady[0], steady[1], steady[2], Named(920003, 1002, late, 8, ProcessLeaks.HandleAtOnce + 2) };
                WinUiChecks.ApplyProcesses(model, crowded);
                model.WatchProcessLeaks(time += step); ++samples;
                var slow = Row(920003);
                Require(pathReads == 2 && asked.Length == 1 && asked[0] == slow.Key && slow.Leak is null && jumper.Leak == atOnce, "The path of a newly marked process was not asked for.");
                model.WatchProcessLeaks(time += step); ++samples;
                Require(pathReads == 2 && slow.Leak is { AtOnce: true } && model.LeakProgram(slow) is (null, "late.exe"),
                    "A path read that outlasted a period held its report back, or a second read started beside it.");
                second.SetResult([(slow.Key, @"Q:\Fixture\late.exe")]);
                model.WatchProcessLeaks(time + 1);
                Require(model.LeakProgram(slow) is (@"Q:\Fixture\late.exe", "late.exe") && slow.Leak is { AtOnce: true }, "A path that arrived late was dropped.");
                held = null;

                // GDI counts come from the background read of the sample before; a process that gives none has gaps, not zeros.
                for (int i = 0; i < 25; ++i) {
                    painted += 150;
                    WinUiChecks.ApplyProcesses(model, crowded);
                    model.WatchProcessLeaks(time += step); ++samples;
                }
                model.WatchProcessLeaks(time + 1);
                Require(guiReads == samples && Row(920004).Leak is { Kind: LeakKind.GdiObjects, AtOnce: false, From: 2000 } growing && growing.To >= 5000
                    && growing.Seconds == (samples - 1) * ProcessLeaks.PeriodSeconds && Row(920002).Leak is null && model.LeakSeries == 4,
                    "Growing GDI counts of the background read were not reported, or a process without counts was.");

                WinUiChecks.ApplyProcesses(model, steady[1], steady[2]);
                Require(jumper.Ended && jumper.Leak == atOnce && jumper.LeakSign.Length == 0 && jumper.LeakText.Length == 0
                    && !jumper.AccessibleName.Contains(atOnce.Text, StringComparison.Ordinal) && !jumper.NameTip.Contains(atOnce.Text, StringComparison.Ordinal),
                    "An ended process kept its leak sign.");
                model.WatchProcessLeaks(time += step);
                Require(model.LeakSeries == 2 && Row(920004).Leak is { Kind: LeakKind.GdiObjects }, "The series of ended processes were kept, or a running one lost its report.");

                ProcessLeaks.Enabled = false;
                model.WatchProcessLeaks(time += step);
                Require(model.LeakSeries == 0 && model.Processes.All(row => row.Leak is null), "Switching the reports off left a series or a mark behind.");
                ProcessLeaks.Enabled = true;
                model.WatchProcessLeaks(time += step);
                Require(model.LeakSeries == 0 && model.Processes.All(row => row.Leak is null), "Switching the reports on sampled at once instead of a period later.");
                model.WatchProcessLeaks(time += step);
                Require(model.LeakSeries == 2, "Switching the reports back on did not start the series again.");
            }
        } finally { ProcessLeaks.Enabled = enabled; }
    }
}

public sealed partial class MainWindow
{
    private const string LeakMutesSetting = "leaks-muted";

    /// <summary>Adds the switch of the leak reports and the row that counts and clears the muted programs.</summary>
    private void RegisterLeakSettings()
    {
        settings.Add(new ToggleSetting(ProcessLeaks.SessionKey, SettingSection.Processes, ProcessLeaks.Title, ProcessLeaks.Description,
            () => ProcessLeaks.Enabled, on => ProcessLeaks.Enabled = on, true) { AutomationId = "setting-leaks", Tip = ProcessLeaks.Tip });
        settings.Add(new ButtonSetting(LeakMutesSetting, SettingSection.Processes, Loc.T("Nehlášené programy"),
            Loc.T("Programy vyřazené příkazem Nehlásit tento program."), Loc.T("Vymazat"), ClearLeakMutes) {
            AutomationId = "setting-leaks-clear", Available = () => LeakMutes.Count > 0, Opened = ShowLeakMutes
        });
    }

    private void ShowLeakMutes() => SetSettingNote(LeakMutesSetting, ProcessLeaks.MutedText(LeakMutes.Count));

    private void ClearLeakMutes()
    {
        if (LeakMutes.Count == 0) return;
        // The button is disabled once nothing is muted, so the focus moves to the switch of the reports first.
        settingRows.Find(row => row.Row.Key == ProcessLeaks.SessionKey)?.Control.Focus(FocusState.Programmatic);
        bool cleared = LeakMutes.Clear();
        if (cleared) model.ShowProcessLeaks();
        Note(cleared ? Loc.T("Znovu se hlásí všechny programy.") : Loc.T("Seznam nehlášených programů se nepodařilo uložit."));
        ShowLeakMutes(); RefreshSettings();
    }

    /// <summary>Adds the command that stops the reports for the program of a marked row; an unmarked row gets none.</summary>
    private void AddLeakItems(MenuFlyout menu, ProcessRow? row, Func<bool> current)
    {
        if (view != DesktopView.Processes || row is not { Ended: false, Leak: not null }) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Nehlásit tento program"), "context-process-leak-mute", true, () => {
            if (!current() || model.LeakProgram(row) is not { } program) return;
            switch (LeakMutes.Add(program.Path, program.Name)) {
                case LeakMuteSave.Saved: model.ShowProcessLeaks(); Note(Loc.F("Program {0} se už nehlásí. Seznam vymažete v Nastavení.", program.Name)); break;
                case LeakMuteSave.Full: Note(Loc.F("Nehlásit lze nejvýše {0} programů.", LeakMuteTable.MaxEntries)); break;
                default: Note(Loc.T("Seznam nehlášených programů se nepodařilo uložit.")); break;
            }
        }));
    }
}
