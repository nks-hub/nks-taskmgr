using Microsoft.UI.Xaml;

namespace NksTaskMgr.WinUI;

public sealed partial class AppHistoryTemplates : ResourceDictionary
{
    public AppHistoryTemplates() { InitializeComponent(); }
}

/// <summary>One line of Historie aplikací; the texts are fixed when the history is read.</summary>
[WinRT.GeneratedBindableCustomProperty]
public sealed partial class AppHistoryRow
{
    internal AppUsage Usage { get; }
    /// <summary>Processor time in seconds, or null when Windows reports no processor speed to convert the cycles with.</summary>
    internal double? CpuSeconds { get; }

    internal AppHistoryRow(AppUsage usage, double? cyclesPerSecond, GlobalObjectSearchPaths paths)
    {
        Usage = usage;
        CpuSeconds = cyclesPerSecond is { } rate ? usage.Cycles / rate : null;
        string identity = usage.Kind == 0 ? paths.DisplayName(usage.Identity) : usage.Identity;
        int version = identity.IndexOf('_');
        Name = usage.Kind switch {
            0 when Path.GetFileName(identity) is { Length: > 0 } file => file,
            2 when version > 0 => identity[..version],
            _ => identity
        };
        Detail = usage.Kind switch { 1 => Loc.F("Služba {0}", identity), 2 => Loc.F("Balíček {0}", identity), _ => identity };
        CpuText = CpuSeconds is { } seconds ? AppHistory.Duration(seconds) : "—";
        NetworkText = Display.Bytes(usage.Sent + usage.Received);
        MeteredText = Display.Bytes(usage.Metered);
        NetworkTip = Loc.F("Odesláno {0} · přijato {1}", Display.Bytes(usage.Sent), Display.Bytes(usage.Received));
    }

    public string Name { get; }
    public string Detail { get; }
    public string CpuText { get; }
    public string NetworkText { get; }
    public string MeteredText { get; }
    public string NetworkTip { get; }
    public override string ToString() => Loc.F("{0}, čas CPU {1}, síť {2}, měřená síť {3}", Name, CpuText, NetworkText, MeteredText);
}
