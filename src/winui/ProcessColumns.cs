using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public sealed partial class ProcessSlot
{
    public ProcessColumns? Columns { get; internal set; }
    public Action<ProcessRow>? ToggleBranch { get; internal set; }
}

public sealed class ProcessColumn(int id, string title, double width, double minimum, bool visible = true)
{
    public int Id { get; } = id;
    public string Title { get; } = title;
    public double Width { get; internal set; } = width;
    public double Minimum { get; } = minimum;
    public bool Visible { get; internal set; } = visible;
    internal double DefaultWidth { get; } = width;
    internal bool DefaultVisible { get; } = visible;
}

/// <summary>Resource columns that show a share in percent instead of the absolute value.</summary>
internal readonly record struct ProcessValuePercent(bool Memory, bool Disk, bool Network);

/// <summary>What the percent texts and memory heat steps are measured against; a total is zero while its percent mode is off.</summary>
internal readonly record struct ProcessValueScale(ProcessValuePercent Percent, ulong PhysicalBytes, double ReadTotal, double WriteTotal, double NetworkTotal);

internal static class ProcessHeat
{
    /// <summary>Lower bounds of heat steps 1 to 4: percent for CPU, GPU and the share of physical memory; MiB/s for I/O and Mb/s for the network.</summary>
    internal static readonly double[] Percent = [1, 5, 15, 40], Rate = [.1, 1, 10, 100];

    /// <summary>Number of thresholds the value reaches; an unknown (negative or NaN) value has step 0.</summary>
    internal static int Step(double value, double[] thresholds)
    {
        int step = 0;
        while (step < thresholds.Length && value >= thresholds[step]) ++step;
        return step;
    }

    /// <summary>Divisor that turns a value into percent of <paramref name="total"/>; without a total every value is 0 %.</summary>
    internal static double PercentOf(double total) => total > 0 ? total / 100 : double.PositiveInfinity;
    internal static string Share(double value, double total) => Display.Number(value / PercentOf(total), " %");
}

public sealed class ProcessColumns
{
    /// <summary>Tints the resource cells by how heavy their value is.</summary>
    public bool HeatMap { get; private set; } = true;
    internal ProcessValuePercent Percent { get; private set; }
    /// <summary>Session values "heat" and "values" (memory, disk and network as 0 or 1).</summary>
    internal string HeatText => HeatMap ? "1" : "0";
    internal string PercentText => string.Join(',', new[] { Percent.Memory, Percent.Disk, Percent.Network }.Select(value => value ? 1 : 0));

    internal void SetDisplay(bool heatMap, ProcessValuePercent percent)
    {
        if (HeatMap == heatMap && Percent == percent) return;
        HeatMap = heatMap; Percent = percent; NotifyChanged();
    }

    /// <summary>Applies the session values written by <see cref="HeatText"/> and <see cref="PercentText"/>; a damaged one keeps the current choice.</summary>
    internal void RestoreDisplay(string? heat, string? values) => SetDisplay(heat is "0" or "1" ? heat == "1" : HeatMap,
        SessionState.Numbers(values) is [int memory and (0 or 1), int disk and (0 or 1), int network and (0 or 1)]
            ? new(memory == 1, disk == 1, network == 1) : Percent);

    /// <summary>Ids from here on are the Details-tab columns, drawn by <see cref="ProcessRowGrid"/> and filled by <see cref="ProcessRow.ExtraText"/>.</summary>
    internal const int FirstExtra = 11;
    /// <summary>The first column whose values are read per process off the UI thread by <see cref="ProcessQueries"/>.</summary>
    internal const int FirstQueried = 23;
    /// <summary>Columns with free text, aligned to the left and sorted by text.</summary>
    internal static bool IsText(int id) => id is >= FirstQueried and <= 29 or FirstMeasured;
    /// <summary>The first column filled from the <see cref="ProcessGpu"/> reading and <see cref="ProcessEnergy"/>: GPU engine, GPU memory and the energy levels.</summary>
    internal const int FirstMeasured = 32;
    // Offered in the Sloupce menu; optional ones stay hidden by default so the default window keeps its width.
    private readonly List<ProcessColumn> columns = [
        new(0, Loc.T("Proces"), 220, 200), new(1, "PID", 66, 56), new(2, "CPU", 72, 64), new(11, Loc.T("Paměť"), 96, 80),
        new(3, Loc.T("Pracovní sada"), 110, 96), new(4, Loc.T("Soukromá paměť"), 118, 104),
        new(5, Loc.T("Čtení I/O"), 96, 84), new(6, Loc.T("Zápis I/O"), 96, 84), new(7, Loc.T("Síť"), 96, 84),
        new(8, Loc.T("Vlákna"), 80, 64, false), new(9, Loc.T("Popisovače"), 100, 80, false), new(10, "GPU", 70, 60),
        new(12, Loc.T("Čas CPU"), 86, 70, false), new(13, Loc.T("Čas spuštění"), 150, 110, false),
        new(14, Loc.T("ID relace"), 76, 64, false), new(15, Loc.T("Špička pracovní sady"), 140, 120, false),
        new(16, Loc.T("Výpadky stránek"), 120, 100, false), new(17, Loc.T("Stránkovaný fond"), 124, 108, false),
        new(18, Loc.T("Nestránkovaný fond"), 136, 120, false), new(19, Loc.T("Základní priorita"), 120, 104, false),
        new(20, Loc.T("Operace čtení"), 112, 96, false), new(21, Loc.T("Operace zápisu"), 116, 100, false),
        new(22, Loc.T("Ostatní operace"), 120, 104, false), new(23, Loc.T("Uživatel"), 120, 80, false),
        new(24, Loc.T("Příkazový řádek"), 300, 120, false), new(25, Loc.T("Cesta"), 260, 80, false),
        new(26, Loc.T("Popis"), 200, 80, false), new(27, Loc.T("Platforma"), 90, 76, false),
        new(28, Loc.T("Zvýšená práva"), 108, 100, false), new(29, Loc.T("Virtualizace UAC"), 124, 112, false),
        new(30, Loc.T("Objekty GDI"), 100, 88, false), new(31, Loc.T("Objekty USER"), 108, 96, false),
        new(32, Loc.T("GPU engine"), 130, 100, false), new(33, Loc.T("Vyhrazená paměť GPU"), 150, 136, false),
        new(34, Loc.T("Sdílená paměť GPU"), 140, 124, false), new(35, Loc.T("Spotřeba energie"), 130, 116, false),
        new(36, Loc.T("Trend spotřeby energie"), 170, 156, false)
    ];
    private readonly int[] defaultOrder;
    private static readonly double[] TenColumnDefaults = [260, 70, 86, 120, 126, 108, 108, 104, 80, 100];
    private bool fillName = true;

    public ProcessColumns() => defaultOrder = columns.Select(column => column.Id).ToArray();
    private int DefaultPosition(int id) => Array.IndexOf(defaultOrder, id);
    private double viewport;
    public IReadOnlyList<ProcessColumn> Items => columns;
    public double MinimumWidth => columns.Where(column => column.Visible).Sum(column => column.Width) + 32;
    public double LayoutWidth => Math.Max(viewport, MinimumWidth);
    internal int Revision { get; private set; }
    public event Action? Changed;

    private void NotifyChanged() { ++Revision; Changed?.Invoke(); }

    /// <summary>Makes the header and every realized row apply themselves again after the theme or high contrast changed.</summary>
    internal void RefreshAppearance() => NotifyChanged();

    public double WidthOf(int id)
    {
        var column = columns.Single(column => column.Id == id);
        return !column.Visible ? 0 : column.Width + (id == 0 && fillName ? Math.Max(0, viewport - MinimumWidth) : 0);
    }

    public void SetViewport(double value)
    {
        if (Math.Abs(viewport - value) < .1) return;
        viewport = value; NotifyChanged();
    }

    public void Resize(int id, double width)
    {
        var column = columns.Single(column => column.Id == id);
        if (id == 0) fillName = false;
        column.Width = Math.Clamp(width, column.Minimum, id == 0 ? 1000 : 500);
        NotifyChanged();
    }

    public void SetVisible(int id, bool visible)
    {
        var column = columns.Single(column => column.Id == id);
        if (id == 0 || column.Visible == visible) return;
        column.Visible = visible; NotifyChanged();
    }

    public bool CanMove(int id, int direction)
    {
        var visible = columns.Where(column => column.Visible).ToList();
        int index = visible.FindIndex(column => column.Id == id);
        return index >= 0 && index + direction >= 0 && index + direction < visible.Count;
    }

    public void Move(int id, int direction)
    {
        if (!CanMove(id, direction)) return;
        var visible = columns.Where(column => column.Visible).ToList();
        int index = visible.FindIndex(column => column.Id == id);
        MoveTo(id, visible[index + direction].Id);
    }

    public void MoveTo(int id, int targetId)
    {
        int from = columns.FindIndex(column => column.Id == id), to = columns.FindIndex(column => column.Id == targetId);
        if (from == to) return;
        var column = columns[from]; columns.RemoveAt(from); columns.Insert(to, column); NotifyChanged();
    }

    public void Reset()
    {
        columns.Sort((a, b) => DefaultPosition(a.Id).CompareTo(DefaultPosition(b.Id)));
        foreach (var column in columns) { column.Width = column.DefaultWidth; column.Visible = column.DefaultVisible; }
        fillName = true; NotifyChanged();
    }

    /// <summary>Order, widths and visibility as "id:width:visible" items, followed by ";fill" while the name column takes the spare width.</summary>
    internal string Serialize() => string.Join(',', columns.Select(column => FormattableString.Invariant($"{column.Id}:{column.Width:0}:{(column.Visible ? 1 : 0)}")))
        + (fillName ? ";fill" : "");

    /// <summary>Applies a layout written by <see cref="Serialize"/>; anything that does not name every column exactly once is refused.</summary>
    internal bool Restore(string text)
    {
        var parts = text.Split(';');
        var items = parts[0].Split(',');
        // A layout saved before newer columns existed lists fewer of them (ten before GPU, eleven before Paměť and the Details columns,
        // 32 before the GPU engine, GPU memory and energy columns).
        if (items.Length < 10 || items.Length > columns.Count) return false;
        var parsed = new List<(int Id, double Width, bool Visible)>();
        foreach (string item in items) {
            var fields = item.Split(':');
            if (fields.Length != 3 || fields[2] is not ("0" or "1")
                || !int.TryParse(fields[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id)
                || !double.TryParse(fields[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out double width)) return false;
            parsed.Add((id, width, fields[2] == "1"));
        }
        if (!parsed.Select(item => item.Id).Order().SequenceEqual(Enumerable.Range(0, items.Length))) return false;
        // Widths left at the old defaults take the narrower new ones, so the added column fits the window they were saved for.
        var byId = columns.ToDictionary(column => column.Id);
        if (items.Length == 10)
            for (int i = 0; i < parsed.Count; ++i)
                if (parsed[i].Width == TenColumnDefaults[parsed[i].Id]) parsed[i] = (parsed[i].Id, byId[parsed[i].Id].DefaultWidth, parsed[i].Visible);
        // New columns go to the end of a rearranged layout; an order nobody changed gets them at their default places.
        bool defaultOrder = parsed.Select(item => item.Id).SequenceEqual(Enumerable.Range(0, items.Length));
        for (int id = items.Length; id < columns.Count; ++id) parsed.Add((id, byId[id].DefaultWidth, byId[id].DefaultVisible));
        if (defaultOrder && items.Length < columns.Count) parsed.Sort((a, b) => DefaultPosition(a.Id).CompareTo(DefaultPosition(b.Id)));
        columns.Clear();
        foreach (var (id, width, visible) in parsed) {
            var column = byId[id];
            column.Width = Math.Clamp(width, column.Minimum, id == 0 ? 1000 : 500); column.Visible = id == 0 || visible;
            columns.Add(column);
        }
        fillName = parts.Length > 1 && parts[1] == "fill"; NotifyChanged();
        return true;
    }

    internal void Apply(Grid grid)
    {
        while (grid.ColumnDefinitions.Count < columns.Count) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int position = 0; position < columns.Count; ++position) {
            var column = columns[position];
            grid.ColumnDefinitions[position].Width = new GridLength(WidthOf(column.Id));
            var cell = (FrameworkElement)grid.Children[column.Id]; Grid.SetColumn(cell, position);
            cell.Visibility = column.Visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
