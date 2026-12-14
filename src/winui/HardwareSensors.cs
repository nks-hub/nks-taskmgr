using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

[Flags]
internal enum GpuSensorKinds { None = 0, Fan = 1, Power = 2, EngineClock = 4, MemoryClock = 8 }

/// <summary>Whether a core of a hybrid processor is one of the faster performance cores or one of the efficiency cores.</summary>
internal enum CoreKind { Unknown, Performance, Efficiency }

/// <summary>Tells the kind of a core from its efficiency class. A processor with one class has no kinds, so nothing is marked on it.</summary>
internal static class CoreKinds
{
    internal static bool IsHybrid(IEnumerable<int> classes)
    {
        int? first = null;
        foreach (int value in classes) {
            if (value < 0) continue;
            if (first is null) first = value;
            else if (value != first) return true;
        }
        return false;
    }

    /// <summary>The highest class of the processor is the performance cores; every class below it is an efficiency class.</summary>
    internal static CoreKind Of(int efficiencyClass, int highest, bool hybrid) =>
        !hybrid || efficiencyClass < 0 ? CoreKind.Unknown : efficiencyClass >= highest ? CoreKind.Performance : CoreKind.Efficiency;

    internal static string Name(CoreKind kind) => kind switch {
        CoreKind.Performance => Loc.T("výkonné jádro"), CoreKind.Efficiency => Loc.T("úsporné jádro"), _ => ""
    };

    /// <summary>One letter for a chart label; empty where the kind is not known.</summary>
    internal static string Letter(CoreKind kind) => kind switch { CoreKind.Performance => "P", CoreKind.Efficiency => "E", _ => "" };
}

/// <summary>The kinds of the logical processors of the machine, as the native collector reported their efficiency classes.</summary>
internal sealed class CoreTopology
{
    private readonly Dictionary<(uint Group, uint Index), int> classes = [];
    private int highest = -1;

    internal bool Hybrid { get; private set; }

    internal void Clear() { classes.Clear(); highest = -1; Hybrid = false; }

    internal void Set(uint group, uint index, int efficiencyClass)
    {
        classes[(group, index)] = efficiencyClass;
        if (efficiencyClass > highest) highest = efficiencyClass;
    }

    internal void Seal()
    {
        int first = -1;
        Hybrid = false;
        foreach (int value in classes.Values) {
            if (value < 0) continue;
            if (first < 0) first = value;
            else if (value != first) { Hybrid = true; break; }
        }
    }

    internal CoreKind KindOf(uint group, uint index) =>
        classes.TryGetValue((group, index), out int value) ? CoreKinds.Of(value, highest, Hybrid) : CoreKind.Unknown;

    /// <summary>The identity of the layout of kinds, so a view that draws them knows when to draw again.</summary>
    internal string Signature => Hybrid ? "hybrid:" + highest + ":" + classes.Count : "";
}

/// <summary>The state of one battery besides its charge and rate, which are the primary and secondary values of its resource.</summary>
public sealed class BatteryModel
{
    public BatteryState State { get; private set; }
    public BatteryFlags Flags { get; private set; }
    public Metric RemainingSeconds { get; private set; } = Missing;
    public Metric WearPercent { get; private set; } = Missing;
    public Metric CycleCount { get; private set; } = Missing;
    public Metric FullChargeWattHours { get; private set; } = Missing;
    public Metric DesignWattHours { get; private set; } = Missing;

    private static Metric Missing => new() { State = SampleState.Unavailable, Source = MetricSource.Battery };

    internal void Apply(in BatteryInfo info)
    {
        State = info.State; Flags = info.Flags;
        RemainingSeconds = info.RemainingSeconds; WearPercent = info.WearPercent; CycleCount = info.CycleCount;
        FullChargeWattHours = info.FullChargeWattHours; DesignWattHours = info.DesignWattHours;
    }

    /// <summary>"Nabíjí se", "Vybíjí se" or the state of a battery that moves no energy; a critical level is named first.</summary>
    public string StateText => (Flags & BatteryFlags.Critical) != 0 ? Loc.T("Kritická úroveň") : State switch {
        BatteryState.Charging => Loc.T("Nabíjí se"),
        BatteryState.Discharging => Loc.T("Vybíjí se"),
        BatteryState.NotCharging => Loc.T("Nenabíjí se, síťové napájení"),
        _ => Loc.T("Stav neznámý")
    };

    /// <summary>"Baterie" or "Baterie 2" as the collector names it, in the UI language.</summary>
    internal static string Title(string native) => native.StartsWith("Baterie", StringComparison.Ordinal) ? Loc.T("Baterie") + native["Baterie".Length..] : native;

    /// <summary>The name of the time the battery reports: to empty while it discharges, to full while it charges.</summary>
    public string RemainingLabel => State == BatteryState.Charging ? Loc.T("Do plného nabití") : Loc.T("Do vybití");

    public string RateLabel => State switch {
        BatteryState.Charging => Loc.T("Nabíjecí výkon"), BatteryState.Discharging => Loc.T("Vybíjecí výkon"), _ => Loc.T("Tok energie")
    };
}

/// <summary>Texts of readings that the hardware may not offer. A missing value is never written as a number; it says why it is missing.</summary>
internal static class HardwareReading
{
    /// <summary>The value in its format, or "Nedostupné · reason" where the reading has none. The reasons are Czech source texts.</summary>
    internal static string Text(Metric metric, Func<double, string> format, bool stale = false,
        string unsupported = "ovladač hodnotu neposkytuje", string unavailable = "hodnota se nehlásí")
    {
        if (stale) return Loc.T("Zastaralá data");
        string Missing(string reason) => Loc.T("Nedostupné") + " · " + Loc.T(reason);
        return metric.State switch {
            SampleState.Valid => format(metric.Value),
            SampleState.Unsupported => Missing(unsupported),
            SampleState.AccessDenied => Loc.T("Chybí oprávnění"),
            SampleState.Error => Missing("hodnota je mimo rozsah"),
            SampleState.First => Loc.T("První vzorek"),
            SampleState.Stale => Loc.T("Zastaralá data"),
            SampleState.Gap => Loc.T("Mezera"),
            _ => Missing(unavailable)
        };
    }

    internal static string Frequency(double megahertz) => megahertz >= 1000 ? Display.Number(megahertz / 1000, " GHz", 2) : Display.Number(megahertz, " MHz", 0);

    internal static string Watts(double value) => Display.Number(value, " W");

    internal static string FanSpeed(double rpm) => Loc.F("{0} ot./min", Display.Number(rpm, "", 0));

    internal static string Percent(double value) => Display.Number(value, " %");

    /// <summary>The time left as "2 h 05 min", or "45 min" under an hour.</summary>
    internal static string Duration(double seconds)
    {
        int minutes = (int)Math.Round(seconds / 60);
        return minutes >= 60 ? Loc.F("{0} h {1} min", minutes / 60, (minutes % 60).ToString("00", Loc.Culture)) : Loc.F("{0} min", minutes);
    }

    /// <summary>"40,0 / 50,0 Wh": what the battery holds when full against what it was built for; a part the battery does not report is said so.</summary>
    internal static string Capacities(BatteryModel battery, bool stale)
    {
        if (stale) return Loc.T("Zastaralá data");
        string One(Metric metric) => metric.State == SampleState.Valid ? Display.Number(metric.Value, "") : Loc.T("nedostupné");
        if (battery.FullChargeWattHours.State == SampleState.Valid || battery.DesignWattHours.State == SampleState.Valid)
            return One(battery.FullChargeWattHours) + " / " + One(battery.DesignWattHours) + " Wh";
        return Text(battery.FullChargeWattHours, _ => "", unsupported: "baterie hlásí jen relativní kapacitu", unavailable: "baterie kapacitu nehlásí");
    }

    /// <summary>The page facts of a battery, in the order they are shown: label and text. The charge and the graph of the rate are not facts.</summary>
    internal static List<(string Label, string Value)> BatteryFacts(BatteryModel battery, Metric rate, bool stale)
    {
        const string Relative = "baterie hlásí jen relativní kapacitu";
        var facts = new List<(string, string)> {
            (Loc.T("Stav"), stale ? Loc.T("Zastaralá data") : battery.StateText),
            (battery.RateLabel, Text(rate, Watts, stale, Relative, "baterie výkon nehlásí"))
        };
        if (battery.State is BatteryState.Charging or BatteryState.Discharging)
            facts.Add((battery.RemainingLabel, Text(battery.RemainingSeconds, Duration, stale, Relative, "baterie čas nehlásí")));
        facts.Add((Loc.T("Opotřebení"), Text(battery.WearPercent, Percent, stale, Relative, "baterie kapacitu nehlásí")));
        if (battery.CycleCount.State == SampleState.Valid) facts.Add((Loc.T("Počet cyklů"), Text(battery.CycleCount, value => Display.Number(value, "", 0), stale)));
        facts.Add((Loc.T("Plná / konstrukční kapacita"), Capacities(battery, stale)));
        return facts;
    }

    /// <summary>
    /// The page facts of a graphics adapter beyond the temperature: one for each sensor that gave a value at least once. A sleeping adapter
    /// is not asked, and says so.
    /// </summary>
    internal static List<(string Label, string Value)> GpuFacts(GpuModel gpu, bool stale, string? asleep)
    {
        string Line(Metric metric, Func<double, string> format) =>
            asleep is not null && !stale && metric.State != SampleState.Valid ? asleep : Text(metric, format, stale, unavailable: "ovladač hodnotu nehlásí");
        string fan = gpu.FanRpm.State == SampleState.Valid && gpu.FanPercent.State == SampleState.Valid && !stale
            ? FanSpeed(gpu.FanRpm.Value) + " · " + Percent(gpu.FanPercent.Value) : Line(gpu.FanRpm, FanSpeed);
        var facts = new List<(string, string)>(4);
        if ((gpu.Offered & GpuSensorKinds.Fan) != 0) facts.Add((Loc.T("Ventilátor GPU"), fan));
        if ((gpu.Offered & GpuSensorKinds.Power) != 0) facts.Add((Loc.T("Příkon GPU"), Line(gpu.Power, value => Loc.F("{0} limitu", Percent(value)))));
        if ((gpu.Offered & GpuSensorKinds.EngineClock) != 0) facts.Add((Loc.T("Takt GPU"), Line(gpu.EngineClock, Frequency)));
        if ((gpu.Offered & GpuSensorKinds.MemoryClock) != 0) facts.Add((Loc.T("Takt paměti GPU"), Line(gpu.MemoryClock, Frequency)));
        return facts;
    }

    internal static string CpuPower(Metric power, bool stale) =>
        Text(power, Watts, stale, unavailable: "hodnota se nehlásí");

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static Metric Valid(double value, MetricSource source = MetricSource.GpuAdapter) => new() { Value = value, State = SampleState.Valid, Source = source };
        static Metric Not(SampleState state, MetricSource source = MetricSource.GpuAdapter) => new() { State = state, Source = source };
        string nothing = Loc.T("Nedostupné");

        Require(Frequency(2100) == Display.Number(2.1, " GHz", 2) && Frequency(810) == Display.Number(810, " MHz", 0) && Frequency(1000) == Display.Number(1, " GHz", 2),
            "A clock was not written in MHz or GHz.");
        Require(Duration(7500) == Loc.F("{0} h {1} min", 2, "05") && Duration(2700) == Loc.F("{0} min", 45) && Duration(0) == Loc.F("{0} min", 0),
            "A remaining time was not written in hours and minutes.");
        Require(Text(Valid(0), Watts) == Watts(0) && Text(Not(SampleState.Unsupported), Watts).StartsWith(nothing, StringComparison.Ordinal)
            && Text(Not(SampleState.Unavailable), Watts) != Watts(0) && Text(Not(SampleState.Error), Watts).StartsWith(nothing, StringComparison.Ordinal)
            && Text(Not(SampleState.AccessDenied), Watts) == Loc.T("Chybí oprávnění") && Text(Valid(5), Watts, stale: true) == Loc.T("Zastaralá data"),
            "A missing reading was written as a number, or a measured zero as missing.");
        Require(Text(Not(SampleState.Unsupported), Watts) != Text(Not(SampleState.Unavailable), Watts), "The reason of a missing reading was lost.");

        var gpu = new GpuModel();
        var all = GpuFacts(gpu, false, null);
        Require(all.Count == 0, "A GPU without sensors took place on the page.");
        gpu.ApplySensors(new GpuSensorInfo {
            FanRpm = Valid(1200), FanPercent = Valid(40), PowerPercent = Valid(85.5), EngineClockMhz = Valid(2100), MemoryClockMhz = Not(SampleState.Unsupported)
        });
        all = GpuFacts(gpu, false, null);
        Require(all[0].Value == FanSpeed(1200) + " · " + Percent(40) && all[1].Value == Loc.F("{0} limitu", Percent(85.5)) && all[2].Value == Frequency(2100)
            && all.Count == 3, "The facts of a GPU with some sensors were wrong.");
        gpu.ApplySensors(new GpuSensorInfo { FanRpm = Valid(0), FanPercent = Valid(0), PowerPercent = Not(SampleState.Unavailable), EngineClockMhz = Not(SampleState.Unavailable), MemoryClockMhz = Not(SampleState.Unavailable) });
        all = GpuFacts(gpu, false, null);
        Require(all.Count == 3 && all[0].Value == FanSpeed(0) + " · " + Percent(0) && all[1].Value.StartsWith(nothing, StringComparison.Ordinal),
            "A stopped fan was not written as zero, or a sensor that stopped answering did not say so.");
        var asleep = GpuFacts(gpu, false, "Uspaná");
        Require(asleep[0].Value == FanSpeed(0) + " · " + Percent(0) && asleep[1].Value == "Uspaná" && asleep[2].Value == "Uspaná", "A sleeping adapter did not say so.");
        Require(GpuFacts(gpu, true, "Uspaná").All(fact => fact.Value == Loc.T("Zastaralá data")), "A stale adapter showed old values.");

        var battery = new BatteryModel();
        battery.Apply(new BatteryInfo {
            State = BatteryState.Discharging, RemainingSeconds = Valid(7500, MetricSource.Battery), WearPercent = Valid(20, MetricSource.Battery),
            CycleCount = Not(SampleState.Unavailable, MetricSource.Battery), FullChargeWattHours = Valid(40, MetricSource.Battery), DesignWattHours = Valid(50, MetricSource.Battery)
        });
        var facts = BatteryFacts(battery, Valid(10, MetricSource.Battery), false);
        Require(facts.Select(fact => fact.Label).SequenceEqual([Loc.T("Stav"), Loc.T("Vybíjecí výkon"), Loc.T("Do vybití"), Loc.T("Opotřebení"), Loc.T("Plná / konstrukční kapacita")])
            && facts[0].Value == Loc.T("Vybíjí se") && facts[1].Value == Watts(10) && facts[2].Value == Loc.F("{0} h {1} min", 2, "05") && facts[3].Value == Percent(20)
            && facts[4].Value == Display.Number(40, "") + " / " + Display.Number(50, "") + " Wh",
            "The facts of a discharging battery were wrong.");
        battery.Apply(new BatteryInfo { State = BatteryState.Charging, Flags = BatteryFlags.OnLine, RemainingSeconds = Valid(3600, MetricSource.Battery), CycleCount = Valid(120, MetricSource.Battery) });
        facts = BatteryFacts(battery, Valid(20, MetricSource.Battery), false);
        Require(facts[1].Label == Loc.T("Nabíjecí výkon") && facts[2].Label == Loc.T("Do plného nabití") && facts[2].Value == Loc.F("{0} h {1} min", 1, "00")
            && facts.Contains((Loc.T("Počet cyklů"), Display.Number(120, "", 0))), "The facts of a charging battery were wrong.");
        battery.Apply(new BatteryInfo { State = BatteryState.NotCharging, Flags = BatteryFlags.OnLine, CycleCount = Not(SampleState.Unavailable, MetricSource.Battery) });
        facts = BatteryFacts(battery, Valid(0, MetricSource.Battery), false);
        Require(facts.Count == 4 && facts[1].Label == Loc.T("Tok energie") && facts[1].Value == Watts(0) && facts.All(fact => fact.Label != Loc.T("Do vybití")), "A battery that moves no energy showed a time.");
        battery.Apply(new BatteryInfo { State = BatteryState.Discharging, Flags = BatteryFlags.Critical,
            WearPercent = Not(SampleState.Unsupported, MetricSource.Battery), FullChargeWattHours = Not(SampleState.Unsupported, MetricSource.Battery), DesignWattHours = Not(SampleState.Unsupported, MetricSource.Battery) });
        facts = BatteryFacts(battery, Not(SampleState.Unsupported, MetricSource.Battery), false);
        Require(facts[0].Value == Loc.T("Kritická úroveň") && facts[1].Value.StartsWith(nothing, StringComparison.Ordinal) && facts[^1].Value.StartsWith(nothing, StringComparison.Ordinal),
            "A relative battery showed values without a unit.");

        Require(CpuPower(Valid(65.5, MetricSource.PerformanceCounter), false) == Watts(65.5) && CpuPower(Not(SampleState.Unavailable, MetricSource.PerformanceCounter), false).StartsWith(nothing, StringComparison.Ordinal),
            "The processor power was wrong.");

        var topology = new CoreTopology();
        for (uint i = 0; i < 4; ++i) topology.Set(0, i, 1);
        topology.Seal();
        Require(!topology.Hybrid && topology.KindOf(0, 0) == CoreKind.Unknown && topology.Signature == "", "A processor with one class was marked.");
        topology.Clear();
        uint[] classes = [2, 2, 1, 1, 0];
        for (uint i = 0; i < classes.Length; ++i) topology.Set(0, i, (int)classes[i]);
        topology.Set(1, 0, -1);
        topology.Seal();
        Require(topology.Hybrid && topology.KindOf(0, 0) == CoreKind.Performance && topology.KindOf(0, 2) == CoreKind.Efficiency && topology.KindOf(0, 4) == CoreKind.Efficiency
            && topology.KindOf(1, 0) == CoreKind.Unknown && topology.KindOf(5, 5) == CoreKind.Unknown && topology.Signature != "",
            "The kinds of a hybrid processor were wrong.");
        Require(CoreKinds.Letter(CoreKind.Performance) == "P" && CoreKinds.Letter(CoreKind.Efficiency) == "E" && CoreKinds.Letter(CoreKind.Unknown) == ""
            && CoreKinds.Name(CoreKind.Unknown) == "" && !CoreKinds.IsHybrid([]) && !CoreKinds.IsHybrid([3, -1]) && CoreKinds.IsHybrid([0, -1, 1]),
            "A core kind name or the hybrid test was wrong.");
        topology.Clear();
        Require(!topology.Hybrid && topology.KindOf(0, 0) == CoreKind.Unknown, "A topology was not cleared.");

        string[] labels = ["Ventilátor GPU", "Příkon GPU", "Takt GPU", "Takt paměti GPU", "Příkon procesoru", "Nabíjí se", "Vybíjí se", "Nenabíjí se, síťové napájení", "Stav neznámý",
            "Kritická úroveň", "Do plného nabití", "Do vybití", "Nabíjecí výkon", "Vybíjecí výkon", "Tok energie", "Opotřebení", "Počet cyklů", "Plná / konstrukční kapacita", "výkonné jádro",
            "úsporné jádro", "Baterie", "Nedostupné", "ovladač hodnotu neposkytuje", "hodnota se nehlásí", "hodnota je mimo rozsah", "ovladač hodnotu nehlásí",
            "baterie hlásí jen relativní kapacitu", "baterie kapacitu nehlásí", "baterie výkon nehlásí", "baterie čas nehlásí",
            "{0} ot./min", "{0} limitu", "{0} h {1} min", "{0} min", "Stav", "nedostupné", "Nabití", "Výkon baterie", "Baterie {0}"];
        foreach (string language in Loc.Languages.Where(language => language != "cs")) {
            var table = Loc.Load(language).Table;
            var missing = labels.Where(label => !table.ContainsKey(label)).ToArray();
            Require(missing.Length == 0, $"Hardware sensor texts without a {language} translation: {string.Join(", ", missing)}");
        }
        App.Trace("Hardware sensors passed: missing readings with their reason, stopped fan, sleeping adapter, battery facts by state, relative capacities, core kinds and translations");
    }
}
