using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public enum ProcessTableValueMode { Own, ProcessWithDescendants }

/// <param name="Partial">A known value that is itself only a lower bound.</param>
internal readonly record struct ProcessBranchMetric(double Value, int Known, bool Overflow, bool Partial = false)
{
    internal static ProcessBranchMetric From(Metric metric, bool current) => current && metric.State == SampleState.Valid
        && double.IsFinite(metric.Value) && metric.Value >= 0 ? new(metric.Value, 1, false) : default;
    internal ProcessBranchMetric Add(ProcessBranchMetric other)
    {
        double value = Value + other.Value;
        bool overflow = Overflow || other.Overflow || !double.IsFinite(value);
        return new(overflow ? 0 : value, Known + other.Known, overflow, Partial || other.Partial);
    }
    internal double SortValue => Known == 0 || Overflow ? double.NegativeInfinity : Value;
    internal string Text(int members, bool incomplete, string unit, double divisor = 1) => Overflow ? Loc.T("Přetečení součtu")
        : Known == 0 ? Loc.T("Měření nedostupné") : (Known != members || incomplete || Partial ? "≥ " : "") + Display.Number(Value / divisor, unit);
    /// <summary>TCP/UDP bytes per second in megabits like the native Task Manager; unavailable without a running ETW capture.</summary>
    internal string NetworkText(int members, bool incomplete, string? unit = null, double divisor = 0) =>
        Known == 0 && !Overflow ? "—" : Text(members, incomplete, unit ?? Display.ProcessNetworkUnit.Unit, divisor == 0 ? Display.ProcessNetworkUnit.Divisor : divisor);
}

internal readonly record struct ProcessBranchBytes(ulong Value, int Known, bool Overflow)
{
    internal ProcessBranchBytes Add(ProcessBranchBytes other)
    {
        bool overflow = Overflow || other.Overflow || ulong.MaxValue - Value < other.Value;
        return new(overflow ? 0 : Value + other.Value, Known + other.Known, overflow);
    }
    internal double SortValue => Known == 0 || Overflow ? double.NegativeInfinity : Value;
    /// <param name="percentOf">Bytes the value is shown as a percent of; zero shows the value itself.</param>
    internal string Text(int members, bool incomplete, double percentOf = 0) => Overflow ? Loc.T("Přetečení součtu") : Known == 0 ? Loc.T("Měření nedostupné")
        : (Known != members || incomplete ? "≥ " : "") + (percentOf > 0 ? ProcessHeat.Share(Value, percentOf) : Display.Number(Value / Display.Mega, Display.MegaUnit, 0));
}

internal readonly record struct ProcessBranchTotal(int Members, bool Incomplete, ProcessBranchMetric Cpu,
    ProcessBranchBytes Working, ProcessBranchBytes Private, ProcessBranchMetric Read, ProcessBranchMetric Write, ProcessBranchMetric Network)
{
    internal static ProcessBranchTotal Own(ProcessRow row, bool incomplete)
    {
        bool current = ProcessTree.HasVerifiedIdentity(row) && !row.Stale;
        return new(1, incomplete, ProcessBranchMetric.From(row.Cpu, current),
            current ? new(row.WorkingBytes, 1, false) : default, current ? new(row.PrivateBytes, 1, false) : default,
            ProcessBranchMetric.From(row.ReadIo, current), ProcessBranchMetric.From(row.WriteIo, current), current ? row.Network : default);
    }
    internal ProcessBranchTotal Add(ProcessBranchTotal other) => new(Members + other.Members, Incomplete || other.Incomplete,
        Cpu.Add(other.Cpu), Working.Add(other.Working), Private.Add(other.Private), Read.Add(other.Read), Write.Add(other.Write), Network.Add(other.Network));
    internal string Description => Loc.F("Proces a ověření potomci: {0} procesů.", Members) + " "
        + (Incomplete ? Loc.T("Neúplné členství: některé vztahy nebo identity nelze ověřit.") + "\n" : "\n")
        + Loc.F("Známé aktuální vzorky: CPU {1}/{0}, RAM {2}/{0}, soukromá paměť {3}/{0}, čtení {4}/{0}, zápis {5}/{0}, síť {6}/{0}.",
            Members, Cpu.Known, Working.Known, Private.Known, Read.Known, Write.Known, Network.Known) + "\n"
        + Loc.T("≥ označuje známou část neúplného součtu. Sdílené stránky RAM mohou být započteny opakovaně.")
        + (Cpu.Overflow || Working.Overflow || Private.Overflow || Read.Overflow || Write.Overflow || Network.Overflow
            ? "\n" + Loc.T("Přetečený součet je nedostupný.") : "");
}

public sealed partial class ProcessRow
{
    private bool tableBranchValues;
    internal ProcessBranchTotal BranchTotal { get; private set; }
    public string TableCpuText => !tableBranchValues || Ended ? CpuText : Stale && BranchTotal.Cpu.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Cpu.Text(BranchTotal.Members, BranchTotal.Incomplete, " %");
    public string TableWorkingText => !tableBranchValues || Ended ? OwnMemoryText(WorkingBytes, WorkingText) : Stale && BranchTotal.Working.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Working.Text(BranchTotal.Members, BranchTotal.Incomplete, MemoryPercentOf);
    public string TablePrivateText => !tableBranchValues || Ended ? OwnMemoryText(PrivateBytes, PrivateText) : Stale && BranchTotal.Private.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Private.Text(BranchTotal.Members, BranchTotal.Incomplete, MemoryPercentOf);
    public string TableReadText => !tableBranchValues || Ended ? Ended || Stale ? ReadText : Display.Metric(ReadIo, ReadUnit.Unit, ReadUnit.Divisor)
        : Stale && BranchTotal.Read.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Read.Text(BranchTotal.Members, BranchTotal.Incomplete, ReadUnit.Unit, ReadUnit.Divisor);
    public string TableWriteText => !tableBranchValues || Ended ? Ended || Stale ? WriteText : Display.Metric(WriteIo, WriteUnit.Unit, WriteUnit.Divisor)
        : Stale && BranchTotal.Write.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Write.Text(BranchTotal.Members, BranchTotal.Incomplete, WriteUnit.Unit, WriteUnit.Divisor);
    public string TableNetworkText => !tableBranchValues || Ended ? Ended || Stale ? NetworkText : Network.NetworkText(1, false, NetworkUnit.Unit, NetworkUnit.Divisor)
        : Stale && BranchTotal.Network.Known == 0 ? Loc.T("Zastaralé") : BranchTotal.Network.NetworkText(BranchTotal.Members, BranchTotal.Incomplete, NetworkUnit.Unit, NetworkUnit.Divisor);

    // Percent modes of the Hodnoty prostředků menu change only these table texts; sorting and the other views keep the values.
    private ProcessValueScale scale;
    private double MemoryPercentOf => scale.Percent.Memory ? scale.PhysicalBytes : 0;
    private (string Unit, double Divisor) ReadUnit => scale.Percent.Disk ? (" %", ProcessHeat.PercentOf(scale.ReadTotal)) : (Display.MegaRateUnit, Display.Mega);
    private (string Unit, double Divisor) WriteUnit => scale.Percent.Disk ? (" %", ProcessHeat.PercentOf(scale.WriteTotal)) : (Display.MegaRateUnit, Display.Mega);
    private (string Unit, double Divisor) NetworkUnit => scale.Percent.Network ? (" %", ProcessHeat.PercentOf(scale.NetworkTotal)) : Display.ProcessNetworkUnit;
    private string OwnMemoryText(ulong bytes, string text) => scale.Percent.Memory && !Ended && !Stale ? ProcessHeat.Share(bytes, scale.PhysicalBytes) : text;

    /// <summary>Sets what the percent texts and the memory heat steps are measured against.</summary>
    internal void SetScale(in ProcessValueScale value, bool notify)
    {
        var old = scale;
        // A share of the momentary disk or network total can move even while the total stays the same.
        if (old == value && !value.Percent.Disk && !value.Percent.Network) return;
        scale = value;
        if (!notify || PropertyChanged is not { } changed) return;
        if (old.Percent.Memory != value.Percent.Memory || old.PhysicalBytes != value.PhysicalBytes) {
            changed(this, new(nameof(TableWorkingText))); changed(this, new(nameof(TablePrivateText))); changed(this, new(ExtraColumnsProperty));
        }
        if (old.Percent.Disk || value.Percent.Disk) { changed(this, new(nameof(TableReadText))); changed(this, new(nameof(TableWriteText))); }
        if (old.Percent.Network || value.Percent.Network) changed(this, new(nameof(TableNetworkText)));
    }

    /// <summary>Heat-map step 0 to 4 of a resource column's cell, from the value the cell shows.</summary>
    internal int HeatStep(int id)
    {
        // The idle process (PID 0) is unused processor time, not load, so it is never tinted.
        if (Ended || Stale || Key.Pid == 0) return 0;
        static double Valid(Metric value) => value.State == SampleState.Valid ? value.Value : 0;
        double memory = ProcessHeat.PercentOf(scale.PhysicalBytes);
        return id switch {
            2 => ProcessHeat.Step(tableBranchValues ? BranchTotal.Cpu.SortValue : Valid(Cpu), ProcessHeat.Percent),
            3 => ProcessHeat.Step((tableBranchValues ? BranchTotal.Working.SortValue : WorkingBytes) / memory, ProcessHeat.Percent),
            4 => ProcessHeat.Step((tableBranchValues ? BranchTotal.Private.SortValue : PrivateBytes) / memory, ProcessHeat.Percent),
            5 => ProcessHeat.Step((tableBranchValues ? BranchTotal.Read.SortValue : Valid(ReadIo)) / 1048576, ProcessHeat.Rate),
            6 => ProcessHeat.Step((tableBranchValues ? BranchTotal.Write.SortValue : Valid(WriteIo)) / 1048576, ProcessHeat.Rate),
            7 => ProcessHeat.Step((tableBranchValues ? BranchTotal.Network : Network).SortValue / 125000, ProcessHeat.Rate),
            10 => ProcessHeat.Step(Valid(Gpu), ProcessHeat.Percent),
            11 => ExtraKnown ? ProcessHeat.Step(Extra.PrivateWorkingSetBytes / memory, ProcessHeat.Percent) : 0,
            _ => 0
        };
    }
    public string TableMetricsDescription => Ended ? Loc.T("Proces byl ukončen; hodnoty již nejsou aktuální.") : tableBranchValues
        ? (Stale ? Loc.T("Procesový inventář je zastaralý.") + "\n" : "") + BranchTotal.Description : Loc.F("Vlastní hodnoty PID {0}, bez potomků.", PidText) + networkTotal;

    internal ProcessBranchMetric Network { get; private set; }
    /// <summary>Received and sent rates of the newest complete ETW window; null when not measured.</summary>
    internal ProcessNetworkRate? NetworkRate { get; private set; }
    public string NetworkText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Network.NetworkText(1, false);
    private string networkTotal = "";
    private bool networkTotalPartial;

    /// <summary>Sets this generation's TCP/UDP rate from the application's ETW capture; null when it is not measured.</summary>
    internal bool SetNetwork(ProcessNetworkRate? rate, bool partial, bool totalPartial, bool notify)
    {
        var value = rate is { } current ? new ProcessBranchMetric(current.PerSecond, 1, false, partial) : default;
        if (value == Network && rate == NetworkRate && totalPartial == networkTotalPartial) return false;
        string bound = partial ? "≥ " : "";
        string total = rate is { } known ? "\n" + known.Detail(bound) + "\n" + known.TotalText + (totalPartial ? "≥ " : "") + Display.Bytes(known.TotalBytes) : "";
        string text = NetworkText, description = TableMetricsDescription;
        Network = value; NetworkRate = rate; networkTotal = total; networkTotalPartial = totalPartial; ++Revision;
        if (notify && text != NetworkText) Notify(nameof(NetworkText));
        if (notify && description != TableMetricsDescription) Notify(nameof(TableMetricsDescription));
        return true;
    }

    internal void SetBranchValues(ProcessBranchTotal total, bool show, bool notify)
    {
        if (BranchTotal == total && tableBranchValues == show) return;
        string[]? before = notify && PropertyChanged is not null ? TableTexts() : null;
        BranchTotal = total; tableBranchValues = show;
        if (before is null) return;
        var after = TableTexts();
        for (int i = 0; i < after.Length; ++i) if (before[i] != after[i]) Notify(TableProperties[i]);
    }

    private static readonly string[] TableProperties = [nameof(TableCpuText), nameof(TableWorkingText), nameof(TablePrivateText),
        nameof(TableReadText), nameof(TableWriteText), nameof(TableNetworkText), nameof(TableMetricsDescription)];
    private string[] TableTexts() => [TableCpuText, TableWorkingText, TablePrivateText, TableReadText, TableWriteText, TableNetworkText, TableMetricsDescription];

    private void NotifyOwnTableValue(string property)
    {
        if (tableBranchValues) return;
        string? tableProperty = property switch {
            nameof(CpuText) => nameof(TableCpuText), nameof(WorkingText) => nameof(TableWorkingText),
            nameof(PrivateText) => nameof(TablePrivateText), nameof(ReadText) => nameof(TableReadText),
            nameof(WriteText) => nameof(TableWriteText), nameof(NetworkText) => nameof(TableNetworkText), _ => null
        };
        if (tableProperty is not null) Notify(tableProperty);
    }
}
