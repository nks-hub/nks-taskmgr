using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace NksTaskMgr.WinUI;

/// <summary>One row of a grouped table: a group (user session, application) with totals, or one of its processes with own values.</summary>
public sealed partial class GroupLine : INotifyPropertyChanged
{
    internal GroupLine(object group, ProcessRow? process, ProcessRow? icon, ProcessApplicationInfo? window = null)
    {
        Group = group; Process = process; IconRow = icon; Window = window;
    }

    internal object Group { get; }
    internal ProcessRow? Process { get; }
    /// <summary>The <see cref="ProcessRow.Revision"/> this line was last formatted from.</summary>
    internal long RowRevision { get; set; } = -1;
    /// <summary>The window of an application this line stands for; null for a group and for a process line.</summary>
    internal ProcessApplicationInfo? Window { get; }
    internal bool IsGroup => Process is null && Window is null;
    internal Action<GroupLine>? Toggle { get; set; }
    public ProcessRow? IconRow { get; }
    public Visibility ProcessIconVisibility => IconRow is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UserIconVisibility => IconRow is null && Picture is null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The account picture of a user session row; null shows the generic user icon.</summary>
    public ImageSource? Picture { get; private set; }
    public Visibility PictureVisibility => Picture is null ? Visibility.Collapsed : Visibility.Visible;

    internal void SetPicture(ImageSource? picture)
    {
        if (ReferenceEquals(Picture, picture)) return;
        Picture = picture;
        foreach (string name in new[] { nameof(Picture), nameof(PictureVisibility), nameof(UserIconVisibility) }) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    public Thickness Indent => new(IsGroup ? 0 : 20 + Depth * 14, 0, 0, 0);
    internal int Depth { get; private set; }

    internal void SetDepth(int depth)
    {
        if (Depth == depth) return;
        Depth = depth; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Indent)));
    }
    public FontWeight TitleWeight => IsGroup ? FontWeights.SemiBold : FontWeights.Normal;

    public string Chevron { get; private set; } = "";
    public string Title { get; private set; } = "";
    public string State { get; private set; } = "";
    public string Cpu { get; private set; } = "";
    public string Memory { get; private set; } = "";
    public string MemoryTip { get; private set; } = "";
    public string Disk { get; private set; } = "";
    public string Network { get; private set; } = "";
    public string Gpu { get; private set; } = "";
    public string Tip { get; private set; } = "";
    internal string Accessible { get; private set; } = "";
    /// <summary>The list container currently showing this line; its screen reader name follows state changes.</summary>
    internal ListViewItem? Container { get; set; }
    // The CPU, memory, I/O, network and GPU cells of that container, and one bit per cell that shows zero or no value.
    private TextBlock[]? valueCells;
    private int quiet;

    /// <summary>Takes the value cells of the container that now shows this line and colours all of them.</summary>
    internal void SetValueCells(TextBlock[] cells) { valueCells = cells; MuteValues(true); }

    /// <summary>
    /// Draws zero and missing values muted. A colour is written only for a cell whose state flipped, or for every cell with <paramref name="all"/>
    /// (a recycled container, a high contrast switch); a container that already shows another line is left alone.
    /// </summary>
    internal void MuteValues(bool all = false)
    {
        int wanted = QuietBits(Appearance.IsHighContrast, Cpu, Memory, Disk, Network, Gpu);
        if (!all && wanted == quiet) return;
        int changed = all ? 31 : wanted ^ quiet; quiet = wanted;
        if (valueCells is not { } cells || Container is not { } item || !ReferenceEquals(item.Content, this)) return;
        for (int i = 0; i < cells.Length; ++i) if ((changed >> i & 1) != 0) QuietValue.Apply(cells[i], (wanted >> i & 1) != 0);
    }

    /// <summary>One bit per value text that reads as zero or is missing; none in high contrast.</summary>
    internal static int QuietBits(bool contrast, string cpu, string memory, string disk, string network, string gpu) => contrast ? 0
        : (QuietValue.Is(cpu) ? 1 : 0) | (QuietValue.Is(memory) ? 2 : 0) | (QuietValue.Is(disk) ? 4 : 0) | (QuietValue.Is(network) ? 8 : 0) | (QuietValue.Is(gpu) ? 16 : 0);
    internal string SortName { get; private set; } = "";
    internal double CpuValue { get; private set; }
    internal double MemoryValue { get; private set; }
    internal double DiskValue { get; private set; }
    internal double NetworkValue { get; private set; }
    internal double GpuValue { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Visibility ChevronVisibility => IsGroup ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChevronSpacerVisibility => IsGroup ? Visibility.Collapsed : Visibility.Visible;
    public string ChevronName => Chevron == "⌄" ? Loc.T("Sbalit") : Loc.T("Rozbalit");

    public void ChevronClick(object sender, RoutedEventArgs args) { if (IsGroup) Toggle?.Invoke(this); }

    internal void Set(string chevron, string title, string state, string cpu, string memory, string memoryTip, string disk, string network, string tip, string accessible)
    {
        if (Chevron != chevron) { Chevron = chevron; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chevron))); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronName))); }
        Update(Title, title, value => Title = value, nameof(Title));
        Update(State, state, value => State = value, nameof(State));
        Update(Cpu, cpu, value => Cpu = value, nameof(Cpu));
        Update(Memory, memory, value => Memory = value, nameof(Memory));
        Update(MemoryTip, memoryTip, value => MemoryTip = value, nameof(MemoryTip));
        Update(Disk, disk, value => Disk = value, nameof(Disk));
        Update(Network, network, value => Network = value, nameof(Network));
        Update(Tip, tip, value => Tip = value, nameof(Tip));
        MuteValues();
        if (Accessible == accessible) return;
        Accessible = accessible;
        if (Container is { } item && ReferenceEquals(item.Content, this)) AutomationProperties.SetName(item, accessible);
    }

    internal void SetSort(string name, double cpu, double memory, double disk, double network)
    {
        SortName = name; CpuValue = cpu; MemoryValue = memory; DiskValue = disk; NetworkValue = network;
    }

    internal void SetGpu(string text, double value) { Update(Gpu, text, written => Gpu = written, nameof(Gpu)); GpuValue = value; MuteValues(); }

    // Writing only changed texts keeps the per-second refresh from re-laying out unchanged cells.
    private void Update(string current, string value, Action<string> assign, string property)
    {
        if (current == value) return;
        assign(value); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    /// <summary>Orders siblings by the clicked column; numbers default to the largest first like Task Manager.</summary>
    internal static int Compare(GroupLine a, GroupLine b, int column, bool descending)
    {
        int order = column switch {
            1 => string.Compare(a.State, b.State, StringComparison.CurrentCultureIgnoreCase),
            2 => a.CpuValue.CompareTo(b.CpuValue), 3 => a.MemoryValue.CompareTo(b.MemoryValue),
            4 => a.DiskValue.CompareTo(b.DiskValue), 5 => a.NetworkValue.CompareTo(b.NetworkValue), 6 => a.GpuValue.CompareTo(b.GpuValue),
            _ => string.Compare(a.SortName, b.SortName, StringComparison.CurrentCultureIgnoreCase)
        };
        if (descending) order = -order;
        return order != 0 ? order : string.Compare(a.SortName, b.SortName, StringComparison.CurrentCultureIgnoreCase);
    }
}

/// <summary>Rows bound to a grouped ListView; small changes move or insert rows, large ones are published as one reset.</summary>
[WinRT.GeneratedWinRTExposedType]
public sealed partial class GroupLines : ObservableCollection<GroupLine>
{
    private bool bulk;

    internal void Sync(IReadOnlyList<GroupLine> wanted)
    {
        if (Count == wanted.Count && this.SequenceEqual(wanted)) return;
        // Count real steps on a copy: one insert near the top shifts every row below it, which is still a single step.
        if (Steps(new List<GroupLine>(this), wanted, 64) > 64) {
            bulk = true;
            try { Clear(); foreach (var line in wanted) Add(line); }
            finally { bulk = false; }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return;
        }
        Steps(this, wanted, int.MaxValue);
    }

    /// <summary>Turns <paramref name="current"/> into <paramref name="wanted"/> by removes, moves and inserts; stops once past <paramref name="limit"/> steps.</summary>
    internal static int Steps(IList<GroupLine> current, IReadOnlyList<GroupLine> wanted, int limit)
    {
        var keep = new HashSet<GroupLine>(wanted); int steps = 0;
        for (int i = current.Count - 1; i >= 0; --i) {
            if (keep.Contains(current[i])) continue;
            current.RemoveAt(i); if (++steps > limit) return steps;
        }
        for (int i = 0; i < wanted.Count; ++i) {
            if (i < current.Count && ReferenceEquals(current[i], wanted[i])) continue;
            int at = current.IndexOf(wanted[i]);
            if (at < 0) current.Insert(i, wanted[i]);
            else if (current is GroupLines lines) lines.Move(at, i);
            else { current.RemoveAt(at); current.Insert(i, wanted[i]); }
            if (++steps > limit) return steps;
        }
        return steps;
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e) { if (!bulk) base.OnCollectionChanged(e); }
    protected override void OnPropertyChanged(PropertyChangedEventArgs e) { if (!bulk) base.OnPropertyChanged(e); }
}
