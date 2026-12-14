namespace NksTaskMgr.WinUI;

/// <summary>Names of the I/O priority hint and the memory priority of a process, and the values an action may set.</summary>
internal static class ProcessPriorities
{
    /// <summary>I/O priority hints a request may set, lowest first; High needs a privilege and is not offered.</summary>
    internal static readonly int[] IoChoices = [0, 1, 2];
    /// <summary>Memory priority levels a request may set, lowest first.</summary>
    internal static readonly int[] MemoryChoices = [1, 2, 3, 4, 5];

    /// <summary>The I/O priority hint 0 (very low) to 4 (critical); a value outside it shows as its number.</summary>
    internal static string IoName(int value) => value switch {
        0 => Loc.T("Velmi nízká"), 1 => Loc.T("Nízká"), 2 => Loc.T("Normální"), 3 => Loc.T("Vysoká"), 4 => Loc.T("Kritická"), _ => value.ToString(Loc.Culture)
    };

    /// <summary>The memory priority 1 (very low) to 5 (normal); a value outside it shows as its number.</summary>
    internal static string MemoryName(int value) => value switch {
        1 => Loc.T("Velmi nízká"), 2 => Loc.T("Nízká"), 3 => Loc.T("Střední"), 4 => Loc.T("Podprůměrná"), 5 => Loc.T("Normální"), _ => value.ToString(Loc.Culture)
    };

    /// <summary>Heading help of the two priority columns.</summary>
    internal static string Help(int column) => column == ProcessColumns.IoPriority
        ? Loc.T("Priorita vstupu a výstupu procesu na discích. Čte se jednou za pár vteřin; pomlčka, když ji Windows neprozradí.")
        : Loc.T("Priorita paměti procesu: stránky procesu s nízkou prioritou Windows odebírá z paměti dřív. Čte se jednou za pár vteřin; pomlčka, když ji Windows neprozradí.");

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(ProcessActionsProtocol.IoPriorityAllowed(0) && ProcessActionsProtocol.IoPriorityAllowed(2) && !ProcessActionsProtocol.IoPriorityAllowed(3)
            && !ProcessActionsProtocol.IoPriorityAllowed(ulong.MaxValue) && !ProcessActionsProtocol.MemoryPriorityAllowed(0) && ProcessActionsProtocol.MemoryPriorityAllowed(1)
            && ProcessActionsProtocol.MemoryPriorityAllowed(5) && !ProcessActionsProtocol.MemoryPriorityAllowed(6)
            && IoChoices.All(value => ProcessActionsProtocol.IoPriorityAllowed((ulong)value)) && MemoryChoices.All(value => ProcessActionsProtocol.MemoryPriorityAllowed((ulong)value)),
            "The priorities the menu offers are not the ones a request accepts.");
        Require(IoName(2) == Loc.T("Normální") && MemoryName(5) == Loc.T("Normální") && IoName(9) == "9" && MemoryName(0) == "0" && IoName(0) != IoName(1),
            "A priority was not named.");
        var row = new ProcessRow(new ProcessKey(new(1, 2), 42, NksTaskMgr.Native.GenerationKind.CreationTime, 7));
        Require(row.ExtraText(ProcessColumns.IoPriority) == "—" && row.ExtraText(ProcessColumns.MemoryPriority) == "—" && row.ExtraSortValue(ProcessColumns.IoPriority) < 0
            && !ProcessColumns.IsQuantity(ProcessColumns.IoPriority) && !ProcessColumns.IsText(ProcessColumns.MemoryPriority), "A priority that was not read was shown as a value.");
        Require(ProcessRow.DecodePriorities(0) == (-1, -1) && ProcessRow.DecodePriorities(3u << 4 | 5u << 8 | 3) == (2, 4) && ProcessRow.DecodePriorities(1u << 4 | 1u << 8) == (0, 0)
            && ProcessRow.DecodePriorities(5u << 4 | 8u << 8) == (4, 7), "Priority bits of a process were not decoded.");
    }
}

public sealed partial class ProcessRow
{
    /// <summary>I/O priority hint 0 to 4 of the process, or -1 when it could not be read.</summary>
    internal int IoPriorityHint { get; private set; } = -1;
    /// <summary>Memory priority of the process, or -1 when it could not be read.</summary>
    internal int MemoryPriorityLevel { get; private set; } = -1;

    /// <summary>
    /// The I/O priority hint and the memory priority from the flag bits of a process in the list: bits 4 to 6 and 8 to 11 hold the
    /// value plus one, zero meaning the collector could not read it, which gives -1.
    /// </summary>
    internal static (int Io, int Memory) DecodePriorities(uint flags) => ((int)(flags >> 4 & 7) - 1, (int)(flags >> 8 & 15) - 1);

    private string PriorityColumnText(int column)
    {
        int value = column == ProcessColumns.IoPriority ? IoPriorityHint : MemoryPriorityLevel;
        return value < 0 ? "—" : column == ProcessColumns.IoPriority ? ProcessPriorities.IoName(value) : ProcessPriorities.MemoryName(value);
    }
}
