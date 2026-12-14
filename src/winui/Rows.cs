using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class ProcessRow : INotifyPropertyChanged
{
    public ProcessRow(ProcessKey key) { Key = key; PidText = key.Pid.ToString(CultureInfo.InvariantCulture); }
    public ProcessKey Key { get; }
    public string PidText { get; }
    public string Name { get; private set; } = string.Empty;
    public string DisplayName => (HasChildren ? Collapsed ? "› " : "⌄ " : "") + Name + StatusSuffix + LeakSign;
    /// <summary>Name, state, PID and the leak report for screen readers; it changes together with <see cref="DisplayName"/>.</summary>
    public string AccessibleName => ProcessNames.Accessible(Description, Name + StatusSuffix, PidText) + (LeakText.Length > 0 ? ", " + LeakText : "")
        + (ProcessSearch.Reason(SearchMatch) is { Length: > 0 } found ? ", " + found : "");
    /// <summary>File description the Name cell shows before the file name; empty in file mode, until it is read and when the file has none.</summary>
    internal string Description => ProcessNames.Description(ProcessNames.Mode, Name, Queried?.Description);
    /// <summary>Whole text of the Name cell: the description, when one is shown, then the file name, the state and the leak sign.</summary>
    internal string LabelText => ProcessNames.Label(Description, Name + StatusSuffix + LeakSign);
    /// <summary>Tooltip of the Name cell; with a description it starts with the untrimmed name, and a leak report ends it.</summary>
    internal string NameTip => ProcessNames.Tip(Description, Name + StatusSuffix + LeakSign, Note) + (LeakText.Length > 0 ? "\n" + LeakText : "")
        + (ProcessSearch.Reason(SearchMatch) is { Length: > 0 } reason ? "\n" + reason : "");
    /// <summary>What the current search text matched this row by; <see cref="SearchHit.None"/> without a search.</summary>
    internal SearchHit SearchMatch { get; private set; }
    /// <summary>The tail of the Name cell that names a wider search match; see <see cref="ProcessSearch.Sign"/>.</summary>
    public string SearchSign => ProcessSearch.Sign(SearchMatch);
    internal bool SetSearchHit(SearchHit hit, bool notify)
    {
        if (SearchMatch == hit) return false;
        SearchMatch = hit;
        if (notify) {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Note)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SearchSign)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
        }
        return true;
    }
    /// <summary>Tells the bound cells that the name texts changed: the name mode was switched or the description arrived.</summary>
    internal void NotifyNameTexts()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
    }
    /// <summary>The state appended to the name: ended, stale, suspended by Windows or a tool, or in efficiency mode.</summary>
    public string StatusSuffix => Ended ? Loc.T(" · ukončeno") : Stale ? Loc.T(" · zastaralé") : Suspended ? Loc.T(" · pozastaveno")
        : Efficiency ? Loc.T(" · režim efektivity") : "";
    /// <summary>Every thread of the process waits suspended.</summary>
    public bool Suspended { get; private set; }
    /// <summary>Windows throttles the execution speed of the process (EcoQoS), as Task Manager's efficiency mode does.</summary>
    public bool Efficiency { get; private set; }
    public uint ParentPid { get; private set; }
    public ulong Created100ns { get; private set; }
    public uint Threads { get; private set; }
    public uint Handles { get; private set; }
    public ulong WorkingBytes { get; private set; }
    public ulong PrivateBytes { get; private set; }
    public Metric Cpu { get; private set; }
    public Metric ReadIo { get; private set; }
    public Metric WriteIo { get; private set; }
    public bool Ended { get; private set; }
    public bool Stale { get; private set; }
    public int Depth { get; private set; }
    public bool HasChildren { get; private set; }
    public bool Collapsed { get; private set; }
    public Thickness Indent => new(Depth * 14, 0, 0, 0);
    public string Note => Ended ? Loc.F("PID {0} · ukončeno", PidText) : Loc.F("PID {0} · {1} vláken", PidText, Threads);
    public string CpuText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Display.Metric(Cpu, " %");
    public string WorkingText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Display.Number(WorkingBytes / Display.Mega, Display.MegaUnit, 0);
    public string PrivateText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Display.Number(PrivateBytes / Display.Mega, Display.MegaUnit, 0);
    public string ReadText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Display.Metric(ReadIo, Display.MegaRateUnit, Display.Mega);
    public string WriteText => Ended ? "" : Stale ? Loc.T("Zastaralé") : Display.Metric(WriteIo, Display.MegaRateUnit, Display.Mega);
    public string ThreadsText => Ended ? "" : Threads.ToString("N0", Loc.Culture);
    public string HandlesText => Ended ? "" : Handles.ToString("N0", Loc.Culture);
    /// <summary>Busiest GPU engine of the process in percent, from <see cref="ProcessGpu"/>.</summary>
    public Metric Gpu { get; private set; }
    public string GpuText => Ended ? "" : Stale || Gpu.State != SampleState.Valid ? "—" : Display.Number(Gpu.Value, " %");

    internal bool SetGpu(Metric value, bool notify)
    {
        if (SameMetric(Gpu, value)) return false;
        string before = GpuText; Gpu = value; Revision++;
        if (notify && before != GpuText) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GpuText)));
        return true;
    }
    /// <summary>Incremented whenever a value shown on a grouped table line changes, so unchanged lines can skip formatting.</summary>
    internal long Revision { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public unsafe void Update(in ProcessInfo source, bool notify = true)
    {
        bool nameChanged = !new ReadOnlySpan<char>(source.Name.Data, checked((int)source.Name.Length)).SequenceEqual(Name.AsSpan());
        bool parentChanged = notify && ParentPid != source.ParentPid, threadsChanged = notify && Threads != source.Threads, handlesChanged = notify && Handles != source.Handles;
        bool workingChanged = notify && WorkingBytes != source.WorkingSetBytes, privateChanged = notify && PrivateBytes != source.PrivateBytes;
        bool cpuChanged = notify && !SameMetric(Cpu, source.CpuPercent), readChanged = notify && !SameMetric(ReadIo, source.ReadIoBytesPerSecond), writeChanged = notify && !SameMetric(WriteIo, source.WriteIoBytesPerSecond);
        bool suspended = (source.Flags & 1) != 0, efficiency = (source.Flags & 2) != 0;
        var (ioPriority, memoryPriority) = DecodePriorities(source.Flags);
        bool prioritiesChanged = IoPriorityHint != ioPriority || MemoryPriorityLevel != memoryPriority;
        bool suspendedChanged = notify && (Suspended != suspended || Efficiency != efficiency);
        if (nameChanged || prioritiesChanged || Suspended != suspended || Efficiency != efficiency || Ended || Stale || WorkingBytes != source.WorkingSetBytes || PrivateBytes != source.PrivateBytes
            || !SameMetric(Cpu, source.CpuPercent) || !SameMetric(ReadIo, source.ReadIoBytesPerSecond) || !SameMetric(WriteIo, source.WriteIoBytesPerSecond)) ++Revision;
        bool statusChanged = notify && (Ended || Stale);
        // Raw values change on nearly every sample while the formatted cell text rarely does; only observed rows pay for the comparison.
        bool track = notify && !statusChanged && PropertyChanged is not null;
        string? cpuBefore = track && cpuChanged ? CpuText : null, workingBefore = track && workingChanged ? WorkingText : null;
        string? privateBefore = track && privateChanged ? PrivateText : null, readBefore = track && readChanged ? ReadText : null;
        string? writeBefore = track && writeChanged ? WriteText : null;
        if (nameChanged) Name = source.Name.Copy();
        ParentPid = source.ParentPid; Threads = source.Threads; Handles = source.Handles;
        WorkingBytes = source.WorkingSetBytes; PrivateBytes = source.PrivateBytes;
        Cpu = source.CpuPercent; ReadIo = source.ReadIoBytesPerSecond; WriteIo = source.WriteIoBytesPerSecond;
        Suspended = suspended; Efficiency = efficiency; IoPriorityHint = ioPriority; MemoryPriorityLevel = memoryPriority;
        Ended = Stale = false;
        if (!notify) return;
        if (statusChanged) { NotifyUpdated(); return; }
        if (nameChanged || suspendedChanged) { Notify(nameof(Name)); Notify(nameof(DisplayName)); Notify(nameof(AccessibleName)); }
        if (prioritiesChanged) Notify(ExtraColumnsProperty);
        if (parentChanged) Notify(nameof(ParentPid));
        if (threadsChanged) { Notify(nameof(Threads)); Notify(nameof(Note)); }
        if (handlesChanged) Notify(nameof(Handles));
        if (workingChanged) { Notify(nameof(WorkingBytes)); if (!track || workingBefore != WorkingText) Notify(nameof(WorkingText)); }
        if (privateChanged) { Notify(nameof(PrivateBytes)); if (!track || privateBefore != PrivateText) Notify(nameof(PrivateText)); }
        if (cpuChanged) { Notify(nameof(Cpu)); if (!track || cpuBefore != CpuText) Notify(nameof(CpuText)); }
        if (readChanged) { Notify(nameof(ReadIo)); if (!track || readBefore != ReadText) Notify(nameof(ReadText)); }
        if (writeChanged) { Notify(nameof(WriteIo)); if (!track || writeBefore != WriteText) Notify(nameof(WriteText)); }
    }

    private static bool SameMetric(Metric left, Metric right) => left.Value.Equals(right.Value) && left.State == right.State && left.Source == right.Source;
    private void Notify(string property)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        NotifyOwnTableValue(property);
    }
    public void NotifyUpdated() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public void SetStatus(bool ended, bool stale, bool notify = true)
    {
        if (Ended == ended && Stale == stale) return;
        Ended = ended; Stale = stale; ++Revision; if (notify) NotifyUpdated();
    }

    public void SetCreatedTime(ulong value) => Created100ns = value;

    /// <summary>Property name raised when any value of the columns from <see cref="ProcessColumns.FirstExtra"/> on changes.</summary>
    internal const string ExtraColumnsProperty = "ExtraColumns";
    internal ulong CpuTime100ns { get; private set; }
    /// <summary>Details-tab counters of this generation; <see cref="ExtraKnown"/> is false when the frame did not carry them.</summary>
    internal ProcessExtraInfo Extra { get; private set; }
    internal bool ExtraKnown { get; private set; }
    /// <summary>Facts read by <see cref="ProcessQueries"/>; null until its background pass reached this process.</summary>
    internal ProcessFacts.Facts? Queried { get; private set; }
    internal ProcessQueries.GuiObjects? GuiObjects { get; private set; }

    internal bool SetExtra(in ProcessExtraInfo value, bool known, ulong cpuTime100ns, bool notify)
    {
        var old = Extra;
        if (known == ExtraKnown && cpuTime100ns == CpuTime100ns && old.PrivateWorkingSetBytes == value.PrivateWorkingSetBytes
            && old.PeakWorkingSetBytes == value.PeakWorkingSetBytes && old.PagedPoolBytes == value.PagedPoolBytes && old.NonpagedPoolBytes == value.NonpagedPoolBytes
            && old.ReadOperations == value.ReadOperations && old.WriteOperations == value.WriteOperations && old.OtherOperations == value.OtherOperations
            && old.PageFaults == value.PageFaults && old.SessionId == value.SessionId && old.BasePriority == value.BasePriority) return false;
        Extra = value; ExtraKnown = known; CpuTime100ns = cpuTime100ns;
        if (notify) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ExtraColumnsProperty));
        return true;
    }

    /// <summary>Counters of this generation from its entry in the system snapshot; <see cref="ProcessExtensionInfo.Missing"/> where Windows lists none.</summary>
    internal ProcessExtensionInfo Extension { get; private set; } = ProcessExtensionInfo.Missing;

    /// <summary>Stores the snapshot entry without a notification; true when the context switch rate, the one value of it with a column of its own, changed.</summary>
    internal bool SetExtension(in ProcessExtensionInfo value)
    {
        bool changed = Extension.State != value.State || !SameMetric(Extension.ContextSwitchesPerSecond, value.ContextSwitchesPerSecond);
        Extension = value;
        return changed;
    }

    internal void NotifyExtraColumns() => Notify(ExtraColumnsProperty);

    internal bool SetQueried(ProcessFacts.Facts? facts, ProcessQueries.GuiObjects? gui, bool notify)
    {
        if (ReferenceEquals(Queried, facts) && GuiObjects == gui) return false;
        string described = Description;
        Queried = facts; GuiObjects = gui;
        if (notify) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ExtraColumnsProperty));
        if (notify && described != Description) NotifyNameTexts();
        return true;
    }

    /// <summary>Cell text of a column from <see cref="ProcessColumns.FirstExtra"/> on: empty while a background read is pending, a dash when unavailable.</summary>
    internal string ExtraText(int id)
    {
        if (id == 11) return Ended ? "" : Stale ? Loc.T("Zastaralé") : !ExtraKnown ? "—"
            : scale.Percent.Memory ? ProcessHeat.Share(Extra.PrivateWorkingSetBytes, scale.PhysicalBytes) : Display.Number(Extra.PrivateWorkingSetBytes / Display.Mega, Display.MegaUnit);
        if (Ended) return "";
        if (id is ProcessColumns.IoPriority or ProcessColumns.MemoryPriority) return PriorityColumnText(id);
        if (id >= ProcessColumns.FirstMeasured) return MeasuredText(id);
        if (id == 12) return CpuTimeText(CpuTime100ns);
        if (id == 13) return Created100ns is > 0 and <= 2650467743999999999 ? Display.Timestamp(DateTime.FromFileTimeUtc((long)Created100ns).ToLocalTime()) : "—";
        if (id >= ProcessColumns.FirstQueried) {
            if (id >= 30) return GuiObjects is not { } gui ? "" : !gui.Available ? "—" : (id == 30 ? gui.Gdi : gui.User).ToString("N0", Loc.Culture);
            if (Queried is not { } facts) return "";
            string text = id switch {
                23 => facts.User[(facts.User.LastIndexOf('\\') + 1)..], 24 => facts.CommandLine, 25 => facts.Path ?? "",
                26 => facts.Path is null ? "" : facts.Description.Length > 0 ? facts.Description : Name,
                27 => facts.Machine switch {
                    0x014c => Loc.T("32bitová"), 0x8664 => ProcessFacts.NativeMachine == 0xaa64 ? Loc.T("x64, emulace") : Loc.T("64bitová"),
                    0xaa64 => "ARM64", 0x01c4 => Loc.T("ARM, 32bitová"), _ => ""
                },
                28 => facts.Elevated switch { 0 => Loc.T("Ne"), 1 => Loc.T("Ano"), _ => "" },
                _ => facts.Virtualization switch { 0 => Loc.T("Nepovoleno"), 1 => Loc.T("Zakázáno"), 2 => Loc.T("Povoleno"), _ => "" }
            };
            return text.Length > 0 ? text : "—";
        }
        if (!ExtraKnown) return "—";
        var extra = Extra;
        return id switch {
            14 => extra.SessionId.ToString(CultureInfo.InvariantCulture),
            15 => Display.Number(extra.PeakWorkingSetBytes / Display.Mega, Display.MegaUnit, 0),
            16 => extra.PageFaults.ToString("N0", Loc.Culture),
            17 => Display.Number(extra.PagedPoolBytes / Display.Kilo, Display.KiloUnit, 0),
            18 => Display.Number(extra.NonpagedPoolBytes / Display.Kilo, Display.KiloUnit, 0),
            19 => PriorityText(extra.BasePriority),
            20 => extra.ReadOperations.ToString("N0", Loc.Culture),
            21 => extra.WriteOperations.ToString("N0", Loc.Culture),
            _ => extra.OtherOperations.ToString("N0", Loc.Culture)
        };
    }

    /// <summary>Text the process table shows in the cell of a column: the composed name in the first one, the formatted value in the others.</summary>
    internal string CellText(int id) => id switch {
        0 => LabelText, 1 => PidText, 2 => TableCpuText, 3 => TableWorkingText, 4 => TablePrivateText, 5 => TableReadText, 6 => TableWriteText,
        7 => TableNetworkText, 8 => ThreadsText, 9 => HandlesText, 10 => GpuText, _ => ExtraText(id)
    };

    /// <summary>Numeric sort key of a column from <see cref="ProcessColumns.FirstExtra"/> on; unknown values sort below every known one.</summary>
    internal double ExtraSortValue(int id) => id switch {
        ProcessColumns.IoPriority => IoPriorityHint,
        ProcessColumns.MemoryPriority => MemoryPriorityLevel,
        >= ProcessColumns.FirstMeasured => MeasuredSortValue(id),
        12 => CpuTime100ns, 13 => Created100ns,
        30 => GuiObjects is { Available: true } gdi ? gdi.Gdi : -1d, 31 => GuiObjects is { Available: true } user ? user.User : -1d,
        _ when !ExtraKnown => -1,
        11 => Extra.PrivateWorkingSetBytes, 14 => Extra.SessionId, 15 => Extra.PeakWorkingSetBytes, 16 => Extra.PageFaults,
        17 => Extra.PagedPoolBytes, 18 => Extra.NonpagedPoolBytes, 19 => Extra.BasePriority, 20 => Extra.ReadOperations,
        21 => Extra.WriteOperations, 22 => Extra.OtherOperations, _ => 0
    };

    /// <summary>Total user and kernel processor time as h:mm:ss, like the CPU time column of Task Manager's Details tab.</summary>
    internal static string CpuTimeText(ulong value)
    {
        ulong seconds = value / 10_000_000;
        return FormattableString.Invariant($"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }

    /// <summary>Priority class of a process base priority (KPRIORITY), with the number for values no class uses.</summary>
    internal static string PriorityText(int value) => value switch {
        4 => Loc.T("Nízká"), 6 => Loc.T("Podprůměrná"), 8 => Loc.T("Normální"), 10 => Loc.T("Nadprůměrná"),
        13 => Loc.T("Vysoká"), 24 => Loc.T("Reálný čas"), _ => value.ToString(CultureInfo.InvariantCulture)
    };

    public void SetTree(int depth, bool children, bool collapsed)
    {
        if (Depth == depth && HasChildren == children && Collapsed == collapsed) return;
        Depth = depth; HasChildren = children; Collapsed = collapsed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Indent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
    }
}
