using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace NksTaskMgr.WinUI;

public sealed partial class ConnectionTemplates : ResourceDictionary
{
    public ConnectionTemplates() { InitializeComponent(); }
}

/// <summary>
/// One row of Spojení a porty. The ends of the socket never change for a row; the state, the owning process and the services
/// it hosts are taken over at every refresh and announced only when a shown text changed.
/// </summary>
public sealed partial class ConnectionLine : INotifyPropertyChanged
{
    private ProcessRow? process;
    private string? description, file, suffix, leak;
    private string processText = "", services = "", stateText = "", tip = "";

    internal ConnectionLine(ConnectionKey key, in ConnectionEntry entry)
    {
        Key = key; Entry = entry;
        PidText = entry.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProtocolText = ConnectionTable.ProtocolText(entry.Protocol, entry.Ipv6);
        LocalText = ConnectionTable.AddressText(entry.Local); LocalPortText = ConnectionTable.PortText(entry.LocalPort);
        // A row without a remote end shows empty cells there, never a zero address or port.
        RemoteText = entry.HasRemote ? ConnectionTable.AddressText(entry.Remote) : "";
        RemotePortText = entry.HasRemote ? ConnectionTable.PortText(entry.RemotePort) : "";
        stateText = ConnectionTable.StateText(entry);
        Compose();
    }

    internal ConnectionKey Key { get; }
    internal ConnectionEntry Entry { get; private set; }
    /// <summary>The live process that owns the socket; null while the process list does not have it.</summary>
    public ProcessRow? Process => process;
    /// <summary>The name cell as the process table writes it, followed by the services of a shared service host.</summary>
    public string ProcessText => processText;
    internal string Services => services;
    public string PidText { get; }
    public string ProtocolText { get; }
    public string LocalText { get; }
    public string LocalPortText { get; }
    public string RemoteText { get; }
    public string RemotePortText { get; }
    public string StateText => stateText;
    public string Tip => tip;
    public FontFamily Mono => UiTypography.Mono;
    internal string AccessibleName { get; private set; } = "";
    public override string ToString() => AccessibleName;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>"address:port" of one end, an IPv6 address in brackets.</summary>
    internal static string End(string address, string port, bool ipv6) => ipv6 ? "[" + address + "]:" + port : address + ":" + port;

    /// <summary>Both ends as one text, the local one first; a row without a remote end has only that one.</summary>
    internal string Ends => End(LocalText, LocalPortText, Entry.Ipv6) + (RemoteText.Length > 0 ? " → " + End(RemoteText, RemotePortText, Entry.Ipv6) : "");

    /// <summary>The cells of the row separated by tabs, in column order.</summary>
    internal string RowText => string.Join('\t', processText, PidText, ProtocolText, LocalText, LocalPortText, RemoteText, RemotePortText, stateText);

    /// <summary>The text of one cell by its column.</summary>
    internal string CellText(int column) => column switch {
        0 => processText, 1 => PidText, 2 => ProtocolText, 3 => LocalText, 4 => LocalPortText, 5 => RemoteText, 6 => RemotePortText, _ => stateText
    };

    /// <summary>The name cell of a process followed by the services it hosts; either part alone when the other is missing.</summary>
    internal static string ProcessLabel(string name, string services) => services.Length == 0 ? name : name.Length == 0 ? services : name + " · " + services;

    /// <summary>Takes over the newest row of the table, the owner and its services; true when the order or the search may have changed.</summary>
    internal bool Update(in ConnectionEntry entry, ProcessRow? owner, string hosted)
    {
        bool changed = false;
        if (Entry.State != entry.State) {
            string text = ConnectionTable.StateText(entry);
            if (text != stateText) { stateText = text; Notify(nameof(StateText)); }
            changed = true;
        }
        Entry = entry;
        // The name texts of a process are cached strings, so equal references mean an unchanged cell; the leak mark is
        // part of the label too and comes and goes without any of them changing.
        string? ownerDescription = owner?.Description, ownerFile = owner?.Name, ownerSuffix = owner?.StatusSuffix, ownerLeak = owner?.LeakSign;
        if (ReferenceEquals(process, owner) && ReferenceEquals(description, ownerDescription) && ReferenceEquals(file, ownerFile)
            && ReferenceEquals(suffix, ownerSuffix) && leak == ownerLeak && ReferenceEquals(services, hosted)) {
            if (changed) Compose();
            return changed;
        }
        bool sameProcess = ReferenceEquals(process, owner);
        process = owner; description = ownerDescription; file = ownerFile; suffix = ownerSuffix; leak = ownerLeak; services = hosted;
        if (!sameProcess) Notify(nameof(Process));
        string label = ProcessLabel(owner?.LabelText ?? "", hosted);
        // New text objects with the old words, as after a reload of the services, change nothing on screen.
        bool relabelled = label != processText;
        if (relabelled) { processText = label; Notify(nameof(ProcessText)); }
        if (changed || relabelled) Compose();
        return changed || relabelled || !sameProcess;
    }

    /// <summary>Order of two rows by the process cell: known processes first, by the text the cell starts with, then by PID.</summary>
    internal static int CompareProcess(ConnectionLine a, ConnectionLine b)
    {
        if (a.process is null != b.process is null) return a.process is null ? 1 : -1;
        int order = a.process is null ? 0 : ProcessNames.Compare(a.description ?? "", a.file ?? "", b.description ?? "", b.file ?? "");
        return order != 0 ? order : a.Entry.Pid.CompareTo(b.Entry.Pid);
    }

    private void Compose()
    {
        string line = "PID " + PidText + " · " + ProtocolText + " · " + Ends + (stateText.Length > 0 ? " · " + stateText : "");
        string text = processText.Length > 0 ? processText + "\n" + line : line;
        if (text != tip) { tip = text; Notify(nameof(Tip)); }
        AccessibleName = (processText.Length > 0 ? processText + ", " : "") + "PID " + PidText + ", " + ProtocolText + ", " + Ends
            + (stateText.Length > 0 ? ", " + stateText : "");
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>
/// Rows bound to the connection list. A few changes are taken out and put in one by one, so the rows on screen stay; a row that
/// only changes its place is removed and inserted, because the list control answers a move with a reset. More than 64 such
/// changes are published as one reset.
/// </summary>
[WinRT.GeneratedWinRTExposedType]
public sealed partial class ConnectionLines : ObservableCollection<ConnectionLine>
{
    private bool bulk;

    /// <summary>Makes the list equal to <paramref name="wanted"/>; true when that was published as a reset.</summary>
    internal bool Sync(IReadOnlyList<ConnectionLine> wanted)
    {
        if (Count == wanted.Count && this.SequenceEqual(wanted)) return false;
        if (Steps(new List<ConnectionLine>(this), wanted, 64) > 64) {
            bulk = true;
            try { Clear(); foreach (var line in wanted) Add(line); }
            finally { bulk = false; }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return true;
        }
        Steps(this, wanted, int.MaxValue);
        return false;
    }

    /// <summary>
    /// Turns <paramref name="current"/> into <paramref name="wanted"/> and returns the number of removes and inserts; stops once
    /// past <paramref name="limit"/> of them.
    /// </summary>
    internal static int Steps(IList<ConnectionLine> current, IReadOnlyList<ConnectionLine> wanted, int limit)
    {
        var place = new Dictionary<ConnectionLine, int>(wanted.Count);
        for (int i = 0; i < wanted.Count; ++i) place[wanted[i]] = i;
        int steps = 0;
        for (int i = current.Count - 1; i >= 0; --i) {
            if (place.ContainsKey(current[i])) continue;
            current.RemoveAt(i); if (++steps > limit) return steps;
        }
        for (int i = 0; i < wanted.Count; ++i) {
            if (i < current.Count && ReferenceEquals(current[i], wanted[i])) continue;
            int at = current.IndexOf(wanted[i]);
            // Of the two rows out of place the one that travels farther is taken out, so a row that sinks far down costs one
            // remove now and one insert when its place is reached, not a step for every row it passes.
            if (at >= 0 && place[current[i]] > at) { current.RemoveAt(i); --i; }
            else {
                if (at >= 0) { current.RemoveAt(at); ++steps; }
                current.Insert(i, wanted[i]);
            }
            if (++steps > limit) return steps;
        }
        return steps;
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e) { if (!bulk) base.OnCollectionChanged(e); }
    protected override void OnPropertyChanged(PropertyChangedEventArgs e) { if (!bulk) base.OnPropertyChanged(e); }
}
