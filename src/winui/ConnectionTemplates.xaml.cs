using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace NksTaskMgr.WinUI;

public sealed partial class ConnectionTemplates : ResourceDictionary
{
    public ConnectionTemplates() { InitializeComponent(); }
}

/// <summary>
/// The text of one cell with the parts the search matched, as start and end offset pairs. A cell gets a new object whenever its
/// text or its matched parts change, so a cell that shows an equal one has nothing to redraw.
/// </summary>
public sealed class ConnectionMark
{
    internal ConnectionMark(string text, int[] ranges, bool mono, bool quiet) { Text = text; Ranges = ranges; Mono = mono; Quiet = quiet; }

    public string Text { get; }
    /// <summary>True for the cells that hold an address or a port.</summary>
    public bool Mono { get; }
    /// <summary>True for the dash of a missing remote end, which is drawn in the quiet text colour.</summary>
    public bool Quiet { get; }
    internal int[] Ranges { get; }
}

/// <summary>
/// A cell of a connection row. The matched parts of the search are drawn in the accent colour, or underlined in high contrast,
/// where the system colours must stay as they are; the text is replaced only when the mark of the cell is another one.
/// </summary>
public sealed partial class ConnectionCell : Grid
{
    private readonly TextBlock text = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private ConnectionMark? mark;
    private bool? mono;
    private bool runs, quiet;

    public ConnectionCell() { Children.Add(text); }

    public ConnectionMark? Mark {
        get => mark;
        set { if (ReferenceEquals(mark, value)) return; mark = value; Render(); }
    }

    private void Render()
    {
        if (mark is null) { if (runs) text.Inlines.Clear(); runs = false; text.Text = ""; return; }
        if (mono != mark.Mono) { mono = mark.Mono; text.FontFamily = mark.Mono ? UiTypography.Mono : UiTypography.Font; }
        if (quiet != mark.Quiet) {
            quiet = mark.Quiet;
            if (quiet) text.Foreground = Display.Brush(0x95a4ad); else text.ClearValue(TextBlock.ForegroundProperty);
        }
        if (mark.Ranges.Length == 0) {
            if (runs) { text.Inlines.Clear(); runs = false; }
            if (text.Text != mark.Text) text.Text = mark.Text;
            return;
        }
        text.Inlines.Clear(); runs = true;
        bool contrast = Appearance.IsHighContrast;
        int at = 0;
        for (int i = 0; i + 1 < mark.Ranges.Length; i += 2) {
            if (mark.Ranges[i] > at) text.Inlines.Add(new Run { Text = mark.Text[at..mark.Ranges[i]] });
            var matched = new Run { Text = mark.Text[mark.Ranges[i]..mark.Ranges[i + 1]] };
            if (contrast) matched.TextDecorations = Windows.UI.Text.TextDecorations.Underline; else matched.Foreground = Display.Brush(ConnectionLine.MatchColor);
            text.Inlines.Add(matched);
            at = mark.Ranges[i + 1];
        }
        if (at < mark.Text.Length) text.Inlines.Add(new Run { Text = mark.Text[at..] });
    }
}

/// <summary>
/// One row of Spojení a porty. The ends of the socket never change for a row; the state, the owning process and the services
/// it hosts are taken over at every refresh and announced only when a shown text changed.
/// </summary>
public sealed partial class ConnectionLine : INotifyPropertyChanged
{
    private ProcessRow? process;
    private string? description, file, suffix, leak;
    private string processText = "", services = "", stateText = "", tip = "", query = "";
    private ConnectionMark processMark = null!, pidMark = null!, localMark = null!, localPortMark = null!, remoteMark = null!, remotePortMark = null!;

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
        Compose(); Remark();
    }

    /// <summary>Palette colour of a matched part of a cell.</summary>
    internal const uint MatchColor = 0x80c5c0;
    /// <summary>The dash shown in the remote cells of a row that has no remote end.</summary>
    internal const string NoRemote = "—";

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
    public ConnectionMark ProcessMark => processMark;
    public ConnectionMark PidMark => pidMark;
    public ConnectionMark LocalMark => localMark;
    public ConnectionMark LocalPortMark => localPortMark;
    public ConnectionMark RemoteMark => remoteMark;
    public ConnectionMark RemotePortMark => remotePortMark;
    public string StateText => stateText;
    public string Tip => tip;
    internal string AccessibleName { get; private set; } = "";
    public override string ToString() => AccessibleName;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>"address:port" of one end, an IPv6 address in brackets.</summary>
    internal static string End(string address, string port, bool ipv6) => ipv6 ? "[" + address + "]:" + port : address + ":" + port;

    /// <summary>Both ends as one text, the local one first; a row without a remote end has only that one.</summary>
    internal string Ends => End(LocalText, LocalPortText, Entry.Ipv6) + (RemoteText.Length > 0 ? " → " + End(RemoteText, RemotePortText, Entry.Ipv6) : "");

    /// <summary>"address:port" of the local end.</summary>
    internal string LocalEnd => End(LocalText, LocalPortText, Entry.Ipv6);

    /// <summary>"address:port" of the remote end; empty for a row without one.</summary>
    internal string RemoteEnd => RemoteText.Length > 0 ? End(RemoteText, RemotePortText, Entry.Ipv6) : "";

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
        if (relabelled) { processText = label; Notify(nameof(ProcessText)); RemarkProcess(); }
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

    /// <summary>
    /// Marks the parts of the cells that the search text matches. A text of digits is a number and marks the whole port or PID cell
    /// that equals it; any other text is marked wherever it occurs in the process, local and remote cell.
    /// </summary>
    internal void Highlight(string text)
    {
        text = text.Trim();
        if (text == query) return;
        query = text; Remark();
    }

    /// <summary>Starts every cell over with a new mark, as after a change of the high contrast state, which marks are drawn by.</summary>
    internal void RefreshMarks()
    {
        processMark = pidMark = localMark = localPortMark = remoteMark = remotePortMark = null!;
        Remark();
    }

    private void RemarkProcess() => Replace(ref processMark, processText, ConnectionTable.TextRanges(query, processText), false, false, nameof(ProcessMark));

    private void Remark()
    {
        RemarkProcess();
        Replace(ref pidMark, PidText, ConnectionTable.NumberRanges(query, PidText, Entry.Pid, true), false, false, nameof(PidMark));
        Replace(ref localMark, LocalText, ConnectionTable.TextRanges(query, LocalText), true, false, nameof(LocalMark));
        Replace(ref localPortMark, LocalPortText, ConnectionTable.NumberRanges(query, LocalPortText, Entry.LocalPort, true), true, false, nameof(LocalPortMark));
        bool remote = Entry.HasRemote;
        Replace(ref remoteMark, remote ? RemoteText : NoRemote, remote ? ConnectionTable.TextRanges(query, RemoteText) : ConnectionTable.NoRanges, true, !remote, nameof(RemoteMark));
        Replace(ref remotePortMark, remote ? RemotePortText : NoRemote, ConnectionTable.NumberRanges(query, RemotePortText, Entry.RemotePort, remote), true, !remote, nameof(RemotePortMark));
    }

    private void Replace(ref ConnectionMark mark, string text, int[] ranges, bool mono, bool quiet, string property)
    {
        if (mark is not null && mark.Text == text && mark.Quiet == quiet && mark.Ranges.AsSpan().SequenceEqual(ranges)) return;
        mark = new ConnectionMark(text, ranges, mono, quiet);
        Notify(property);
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
