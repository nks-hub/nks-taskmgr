using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Small rules that tie the graphs of Výkon to the other pages, kept apart from the windows so that they can be checked with invented values.</summary>
internal static class GraphUx
{
    /// <summary>The column of the table of processes that ranks by what the graph of a device shows.</summary>
    internal static int ColumnFor(ResourceKind kind) => kind switch {
        ResourceKind.Memory => HistoryProcessLines.ColumnMemory, ResourceKind.Disk => HistoryProcessLines.ColumnDisk,
        ResourceKind.Network => HistoryProcessLines.ColumnNetwork, _ => HistoryProcessLines.ColumnCpu
    };

    /// <summary>The place of a quantity in the list of Historie, or -1 when the list does not hold it.</summary>
    internal static int ChoiceIndex(IReadOnlyList<HistoryChoice> choices, HistorySeriesKey key)
    {
        for (int i = 0; i < choices.Count; ++i) if (choices[i].Key == key) return i;
        return -1;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(ColumnFor(ResourceKind.Cpu) == HistoryProcessLines.ColumnCpu && ColumnFor(ResourceKind.Memory) == HistoryProcessLines.ColumnMemory
            && ColumnFor(ResourceKind.Disk) == HistoryProcessLines.ColumnDisk && ColumnFor(ResourceKind.Network) == HistoryProcessLines.ColumnNetwork
            && ColumnFor(ResourceKind.Gpu) == HistoryProcessLines.ColumnCpu, "A device did not rank the processes of Historie by its own quantity.");
        var cpu = new HistoryChoice(new(HistoryChannel.Primary, 0, 0, "cpu", ""), "CPU", ChartUnit.Percent, 0, 100);
        var net = new HistoryChoice(new(HistoryChannel.Primary, 0, 0, "net:1", ""), "Net", ChartUnit.BitsPerSecond, 0, 0);
        var up = new HistoryChoice(new(HistoryChannel.Upload, 0, 0, "net:1", ""), "Up", ChartUnit.BitsPerSecond, 0, 0);
        HistoryChoice[] choices = [cpu, net, up];
        Require(ChoiceIndex(choices, net.Key) == 1 && ChoiceIndex(choices, up.Key) == 2 && ChoiceIndex(choices, new(HistoryChannel.Primary, 0, 0, "net:2", "")) == -1
            && ChoiceIndex([], cpu.Key) == -1, "The quantity of a graph was not found in the list of Historie.");
    }
}
