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

/// <summary>Zero and missing values of the tables are drawn in the secondary text colour, so the rows that do something stand out.</summary>
internal static class QuietValue
{
    /// <summary>The secondary text of the palette; in high contrast nothing is muted, see <see cref="Apply"/>.</summary>
    internal static Microsoft.UI.Xaml.Media.SolidColorBrush Brush => Display.Brush(0x95a4ad);

    /// <summary>
    /// True for the dash of a missing value and for a number that reads as zero in any display format:
    /// "0", "0,0 %", "0.0 MiB/s", "≥ 0,0 %", "0 B", "0:00:00". State texts and empty cells are not quiet.
    /// </summary>
    internal static bool Is(string text)
    {
        if (text.Length == 0) return false;
        if (text == "—") return true;
        int i = text.StartsWith("≥ ", StringComparison.Ordinal) ? 2 : 0;
        bool zero = false;
        for (; i < text.Length; ++i) {
            char c = text[i];
            if (c == '0') zero = true;
            else if (c is >= '1' and <= '9') return false;
            // Decimal, group and time separators of the supported languages; anything else starts the unit.
            else if (c is not (',' or '.' or ':' or ' ' or '\u00a0' or '\u202f' or '\'' or '’')) break;
        }
        if (!zero) return false;
        for (; i < text.Length; ++i) if (char.IsAsciiDigit(text[i])) return false;
        return true;
    }

    /// <summary>Mutes or restores a value cell; restoring clears the local colour, so a selected row keeps the colour its container gives it.</summary>
    internal static void Apply(TextBlock cell, bool quiet)
    {
        if (quiet && !Appearance.IsHighContrast) cell.Foreground = Brush; else cell.ClearValue(TextBlock.ForegroundProperty);
    }

    /// <summary>WCAG contrast ratio of two opaque sRGB colours given as 0xRRGGBB.</summary>
    internal static double Contrast(uint first, uint second)
    {
        static double Luminance(uint color)
        {
            static double Channel(uint value) { double c = value / 255d; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
            return 0.2126 * Channel(color >> 16 & 0xff) + 0.7152 * Channel(color >> 8 & 0xff) + 0.0722 * Channel(color & 0xff);
        }
        double a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        // Czech, Slovak, Polish and German write a decimal comma, English a point.
        foreach (string text in new[] { "—", "0", "0 %", "0,0 %", "0.0 %", "0,0 MiB/s", "0.0 MiB/s", "0,00 GiB", "0 B", "0 MiB", "≥ 0,0 %", "≥ 0.0 Mb/s", "0:00:00",
                     Display.Number(0, " %"), Display.Number(0.04, " MiB/s"), Display.Number(0.4, " MiB", 0), Display.Bytes(0), 0.ToString("N0", Loc.Culture), ProcessRow.CpuTimeText(0) })
            Require(Is(text), "A zero or missing value was not recognised: " + text);
        foreach (string text in new[] { "", "0,1 %", "0.1 %", "10 %", "100", "1 024", "1,024", "≥ 0,1 %", "0:00:01", "10:00:00", "-", "GPU 0 - 3D", "x64", "0x10",
                     Loc.T("Zastaralé"), Loc.T("Měření nedostupné"), Loc.T("První vzorek"), Display.Number(0.06, " %"), Display.Number(0.6, " MiB", 0), Display.Bytes(1),
                     1.ToString("N0", Loc.Culture), ProcessRow.CpuTimeText(10_000_000) })
            Require(!Is(text), "A value or a state text was taken for zero: " + text);
        Require(ProcessColumns.IsQuantity(2) && ProcessColumns.IsQuantity(7) && ProcessColumns.IsQuantity(8) && ProcessColumns.IsQuantity(12) && ProcessColumns.IsQuantity(30)
            && !ProcessColumns.IsQuantity(0) && !ProcessColumns.IsQuantity(1) && !ProcessColumns.IsQuantity(14) && !ProcessColumns.IsQuantity(19)
            && !ProcessColumns.IsQuantity(24) && !ProcessColumns.IsQuantity(26) && !ProcessColumns.IsQuantity(32), "A name, identifier or text column was taken for a value column.");
        Require(GroupLine.QuietBits(false, "0,0 %", "12 MiB", "0.0 MiB/s", "—", "") == (1 | 4 | 8) && GroupLine.QuietBits(false, "≥ 0,1 %", "0 MiB", "1,5 MiB/s", "0,2 Mb/s", "0 %") == (2 | 16)
            && GroupLine.QuietBits(true, "0 %", "0 MiB", "—", "—", "—") == 0, "A grouped table line muted the wrong values or muted in high contrast.");
        // Secondary text must stay readable (WCAG AA for small text) on a plain, a hovered and a selected row of the dark and the light palette.
        Require(Math.Abs(Contrast(0x000000, 0xffffff) - 21) < 0.01, "The contrast ratio of black on white is not 21.");
        foreach (uint fill in new uint[] { 0x171d21, 0x263138, 0x28343b })
            foreach (bool dark in new[] { true, false })
                Require(Contrast(ThemePalette.Resolve(0x95a4ad, dark), ThemePalette.Resolve(fill, dark)) >= 4.5,
                    $"The muted value colour lost its contrast against the row fill {fill:x6} of the {(dark ? "dark" : "light")} palette.");
        static uint Rgb(Windows.UI.Color color) => (uint)(color.R << 16 | color.G << 8 | color.B);
        Require(Appearance.IsHighContrast || Contrast(Rgb(ThemePalette.Color(0x95a4ad)), Rgb(ThemePalette.Color(0x171d21))) >= 4.5,
            "The muted value colour of the current palette is too close to the row background.");
    }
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
    /// <summary>The command line and the path are drawn in <see cref="UiTypography.Mono"/>; every other column keeps the interface font.</summary>
    internal static bool IsMono(int id) => id is 24 or 25;
    /// <summary>
    /// The first column filled from the <see cref="ProcessGpu"/> reading and <see cref="ProcessEnergy"/>: GPU engine, GPU memory and the energy levels.
    /// <see cref="ContextSwitches"/> follows them.
    /// </summary>
    internal const int FirstMeasured = 32;
    /// <summary>Context switches per second from the process entry of the system snapshot; a dash where Windows does not list them.</summary>
    internal const int ContextSwitches = 37;
    /// <summary>I/O priority hint and memory priority of the process, read from the flag bits the collector keeps beside each process.</summary>
    internal const int IoPriority = 38, MemoryPriority = 39;
    /// <summary>Columns whose zero or missing value is drawn muted: all but the name, the identifiers (PID, session), the priority class and the text columns.</summary>
    internal static bool IsQuantity(int id) => id is not (0 or 1 or 14 or 19 or IoPriority or MemoryPriority) && !IsText(id);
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
        new(36, Loc.T("Trend spotřeby energie"), 170, 156, false), new(ContextSwitches, Loc.T("Přepnutí kontextu/s"), 150, 136, false),
        new(IoPriority, Loc.T("Priorita I/O"), 110, 96, false), new(MemoryPriority, Loc.T("Priorita paměti"), 124, 108, false)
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

    /// <summary>Space the header and every row keep free on the left and on the right of their cells.</summary>
    internal const double SidePadding = 16;

    /// <summary>
    /// Sets a column as wide as its heading and the texts of its cells on screen need, with 2 DIP to spare for rounding.
    /// <see cref="Resize"/> keeps the column between its minimum and the largest width a column may have.
    /// </summary>
    internal void Fit(int id, double heading, double cells) => Resize(id, Math.Ceiling(Math.Max(heading, cells)) + 2);

    /// <summary>Id of the visible column at a horizontal offset from the left edge of the header or of a row; null beside the cells.</summary>
    internal int? ColumnAt(double x)
    {
        double left = SidePadding;
        if (x < left) return null;
        foreach (var column in columns) {
            if (!column.Visible) continue;
            double width = WidthOf(column.Id);
            if (x < left + width) return column.Id;
            left += width;
        }
        return null;
    }

    internal string Title(int id) => columns.Single(column => column.Id == id).Title;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var layout = new ProcessColumns();
        // Default order: Proces 220, PID 66, CPU 72, Paměť 96, Pracovní sada 110, Soukromá paměť 118, Čtení 96, Zápis 96, Síť 96, then GPU; Vlákna and Popisovače are hidden.
        Require(layout.ColumnAt(-1) is null && layout.ColumnAt(SidePadding - .5) is null && layout.ColumnAt(SidePadding) == 0 && layout.ColumnAt(SidePadding + 219.5) == 0
            && layout.ColumnAt(SidePadding + 220) == 1 && layout.ColumnAt(SidePadding + 286) == 2 && layout.ColumnAt(SidePadding + 358) == 11
            && layout.ColumnAt(SidePadding + 970) == 10 && layout.ColumnAt(SidePadding + 1039.5) == 10 && layout.ColumnAt(SidePadding + 1040) is null,
            "A horizontal offset in the process table maps to the wrong column.");
        layout.MoveTo(2, 1);
        Require(layout.ColumnAt(SidePadding + 220) == 2 && layout.ColumnAt(SidePadding + 292) == 1, "A moved column is not found at its new place.");
        layout.Fit(2, 80.2, 70); Require(layout.WidthOf(2) == 83, "A fitted column does not take the width of its heading.");
        layout.Fit(2, 40, 90.5); Require(layout.WidthOf(2) == 93, "A fitted column does not take the width of its widest cell.");
        layout.Fit(2, 10, 20); Require(layout.WidthOf(2) == 64, "A fitted column went below its minimum width.");
        layout.SetVisible(24, true); layout.Fit(24, 100, 5000); Require(layout.WidthOf(24) == 500, "A fitted column went above the largest column width.");
        layout.Fit(0, 60, 310.2);
        Require(layout.WidthOf(0) == 313 && layout.Serialize().Contains("0:313:1", StringComparison.Ordinal) && layout.Serialize().Contains("2:64:1", StringComparison.Ordinal)
            && !layout.Serialize().EndsWith(";fill", StringComparison.Ordinal), "A fitted width is not saved like a width set by dragging.");
        Require(layout.Title(1) == "PID" && layout.Title(2) == "CPU", "A column title is looked up by position instead of by id.");
        Require(Enumerable.Range(0, layout.Items.Count).Where(IsMono).SequenceEqual([24, 25]) && IsText(24) && IsText(25) && !IsQuantity(24) && !IsQuantity(25),
            "The monospaced font is not limited to the command line and the path, or reached a numeric column.");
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
        // 32 before the GPU engine, GPU memory and energy columns, 37 before the context switch column).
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
