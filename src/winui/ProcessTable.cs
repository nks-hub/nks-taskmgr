using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.ComponentModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace NksTaskMgr.WinUI;

public sealed partial class ProcessTable : Grid
{
    internal const double RowHeight = 28;
    private readonly Grid content = new(), header = new() { Background = Display.Brush(0x1d252a), Padding = new Thickness(16, 0, 16, 0) };
    private readonly ScrollViewer scroll;
    private readonly ListView list;
    private static TextBlock? probe;
    private readonly Dictionary<int, Button> headings = [];
    // The line above a resource column's name carries the system-wide value; other columns leave it empty.
    private readonly Dictionary<int, (ProcessColumn Column, TextBlock Title, TextBlock Total)> captions = [];
    private ProcessValuePercent shownPercent;
    private int? draggedColumn;
    private int sortColumn;
    private bool descending, branchValues, held;
    /// <summary>Stands in for the sort arrow while the row order is held under the pointer; a character of the interface font, not an emoji.</summary>
    internal const string HeldMark = " ‖";
    internal bool Held => held;
    public ProcessColumns Columns { get; } = new();
    internal Grid Header => header;
    internal ScrollViewer HorizontalScroll => scroll;

    public ProcessTable(ListView rows, Action<int> sort)
    {
        list = rows;
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        content.RowDefinitions.Add(new RowDefinition());
        // ProcessColumns.Apply finds a heading by its id, so the cells are added in id order rather than display order.
        foreach (var column in Columns.Items.OrderBy(column => column.Id)) {
            var cell = new Grid();
            var side = column.Id == 0 || ProcessColumns.IsText(column.Id) ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            var total = new TextBlock { FontSize = 12, FontFamily = UiTypography.Font, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Height = 17, HorizontalAlignment = side };
            var title = new TextBlock { Text = column.Title, FontSize = 11, FontFamily = UiTypography.Font, HorizontalAlignment = side };
            var caption = new StackPanel(); caption.Children.Add(total); caption.Children.Add(title);
            captions.Add(column.Id, (column, title, total));
            var button = new Button {
                Content = caption, Height = 41, MinHeight = 0, Padding = new Thickness(0, 0, 12, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = side, VerticalContentAlignment = VerticalAlignment.Bottom,
                Background = Display.Brush(0x1d252a), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0), CanDrag = true, AllowDrop = true
            };
            AutomationProperties.SetAutomationId(button, "process-column-" + column.Id);
            button.Click += (_, _) => sort(column.Id);
            button.ContextFlyout = ColumnMenu(column);
            button.DragStarting += (_, args) => { draggedColumn = column.Id; args.Data.SetText(column.Title); args.Data.RequestedOperation = DataPackageOperation.Move; };
            button.DropCompleted += (_, _) => draggedColumn = null;
            button.DragOver += (_, args) => { args.AcceptedOperation = draggedColumn.HasValue ? DataPackageOperation.Move : DataPackageOperation.None; args.Handled = true; };
            button.Drop += (_, args) => {
                if (draggedColumn is int id) { Columns.MoveTo(id, column.Id); args.AcceptedOperation = DataPackageOperation.Move; }
                draggedColumn = null; args.Handled = true;
            };
            headings.Add(column.Id, button); cell.Children.Add(button);
            var area = new ColumnResizeArea { Width = 8, HorizontalAlignment = HorizontalAlignment.Right };
            var grip = new Thumb { Style = (Style)Application.Current.Resources["ColumnGripStyle"] }; area.Children.Add(grip);
            AutomationProperties.SetName(grip, Loc.F("Šířka sloupce {0}", column.Title));
            double initial = 0, delta = 0;
            // A double-click fits the column. Its second press also starts a drag, whichever of the two is reported first;
            // that drag must not move the fitted column, so its deltas are dropped until it completes.
            bool dragging = false, fitted = false; long fitAt = -1000;
            grip.DragStarted += (_, _) => { dragging = true; initial = Columns.WidthOf(column.Id); delta = 0; fitted = Environment.TickCount64 - fitAt < 300; };
            grip.DragDelta += (_, args) => { if (fitted) return; delta += args.HorizontalChange; Columns.Resize(column.Id, initial + delta); };
            grip.DragCompleted += (_, _) => { dragging = false; fitted = false; };
            grip.DoubleTapped += (_, args) => { args.Handled = true; fitAt = Environment.TickCount64; fitted = dragging; AutoFit(column.Id); };
            cell.Children.Add(area); header.Children.Add(cell);
        }
        content.Children.Add(header); Grid.SetRow(rows, 1); content.Children.Add(rows);
        ScrollViewer.SetHorizontalScrollBarVisibility(rows, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollMode(rows, ScrollMode.Disabled);
        scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, args) => Columns.SetViewport(args.NewSize.Width);
        Appearance.Changed += () => Columns.RefreshAppearance();
        // The help of the read, write and network headings names the source of their values.
        ProcessNetwork.SourcesChanged += UpdateHeadings;
        Columns.Changed += Apply;
        Children.Add(scroll); Apply(); SetSort(0, false);
    }

    private MenuFlyout ColumnMenu(ProcessColumn column)
    {
        var menu = new MenuFlyout();
        MenuFlyoutItem Item(string text, Action action) {
            var item = new MenuFlyoutItem { Text = text }; item.Click += (_, _) => action(); menu.Items.Add(item); return item;
        }
        var left = Item(Loc.T("Přesunout doleva"), () => Columns.Move(column.Id, -1));
        var right = Item(Loc.T("Přesunout doprava"), () => Columns.Move(column.Id, 1));
        menu.Items.Add(new MenuFlyoutSeparator());
        var narrower = Item(Loc.T("Zúžit o 20 bodů"), () => Columns.Resize(column.Id, Columns.WidthOf(column.Id) - 20));
        var wider = Item(Loc.T("Rozšířit o 20 bodů"), () => Columns.Resize(column.Id, Columns.WidthOf(column.Id) + 20));
        // The keyboard way to what a double-click on the column's right edge does.
        AutomationProperties.SetAutomationId(Item(Loc.T("Přizpůsobit šířku obsahu"), () => AutoFit(column.Id)), "process-column-fit");
        if (column.Id != 0) { menu.Items.Add(new MenuFlyoutSeparator()); Item(Loc.T("Skrýt sloupec"), () => Columns.SetVisible(column.Id, false)); }
        menu.Opening += (_, _) => {
            left.IsEnabled = Columns.CanMove(column.Id, -1); right.IsEnabled = Columns.CanMove(column.Id, 1);
            narrower.IsEnabled = Columns.WidthOf(column.Id) > column.Minimum; wider.IsEnabled = Columns.WidthOf(column.Id) < (column.Id == 0 ? 1000 : 500);
        };
        return menu;
    }

    public MenuFlyout VisibilityMenu()
    {
        var menu = new MenuFlyout();
        foreach (var column in Columns.Items.OrderBy(column => column.Id)) {
            var item = new ToggleMenuFlyoutItem { Text = column.Title, IsEnabled = column.Id != 0 };
            item.Click += (_, _) => Columns.SetVisible(column.Id, item.IsChecked);
            menu.Opening += (_, _) => item.IsChecked = column.Visible; menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var reset = new MenuFlyoutItem { Text = Loc.T("Obnovit výchozí sloupce") }; reset.Click += (_, _) => Columns.Reset(); menu.Items.Add(reset);
        menu.Items.Add(new MenuFlyoutSeparator());
        var names = new ToggleMenuFlyoutItem { Text = Loc.T("Název jako popis a soubor") };
        AutomationProperties.SetName(names, names.Text); AutomationProperties.SetAutomationId(names, "process-name-description");
        names.Click += (_, _) => ProcessNames.Mode = names.IsChecked ? ProcessNameMode.Description : ProcessNameMode.File;
        menu.Opening += (_, _) => names.IsChecked = ProcessNames.Mode == ProcessNameMode.Description; menu.Items.Add(names);
        var heat = new ToggleMenuFlyoutItem { Text = Loc.T("Barevné odstupňování hodnot") };
        AutomationProperties.SetAutomationId(heat, "process-heat-map");
        ToolTipService.SetToolTip(heat, Loc.T("Podbarví buňky CPU, paměti, I/O, sítě a GPU podle velikosti hodnoty. Ve vysokém kontrastu se nepodbarvuje."));
        heat.Click += (_, _) => Columns.SetDisplay(heat.IsChecked, Columns.Percent);
        menu.Opening += (_, _) => heat.IsChecked = Columns.HeatMap; menu.Items.Add(heat);
        var panel = new ToggleMenuFlyoutItem { Text = ProcessPanel.Title };
        AutomationProperties.SetName(panel, panel.Text); AutomationProperties.SetAutomationId(panel, "process-panel-toggle");
        ToolTipService.SetToolTip(panel, ProcessPanel.Description);
        panel.Click += (_, _) => ProcessPanel.Enabled = panel.IsChecked;
        menu.Opening += (_, _) => panel.IsChecked = ProcessPanel.Enabled; menu.Items.Add(panel);
        var values = new MenuFlyoutSubItem { Text = Loc.T("Hodnoty prostředků") };
        AutomationProperties.SetAutomationId(values, "process-resource-values");
        void Choice(string name, string id, string help, Func<ProcessValuePercent, bool> get, Func<ProcessValuePercent, bool, ProcessValuePercent> set) {
            var resource = new MenuFlyoutSubItem { Text = name };
            AutomationProperties.SetAutomationId(resource, "process-values-" + id);
            foreach (bool percent in new[] { false, true }) {
                var item = new RadioMenuFlyoutItem { Text = percent ? Loc.T("Procenta") : Loc.T("Hodnoty"), GroupName = "process-values-" + id };
                AutomationProperties.SetAutomationId(item, "process-values-" + id + (percent ? "-percent" : "-values"));
                if (percent) ToolTipService.SetToolTip(item, help);
                item.Click += (_, _) => Columns.SetDisplay(Columns.HeatMap, set(Columns.Percent, percent));
                menu.Opening += (_, _) => item.IsChecked = get(Columns.Percent) == percent;
                resource.Items.Add(item);
            }
            values.Items.Add(resource);
        }
        Choice(Loc.T("Paměť"), "memory", MemoryPercentHelp, percent => percent.Memory, (percent, value) => percent with { Memory = value });
        Choice(Loc.T("Disk"), "disk", SharePercentHelp, percent => percent.Disk, (percent, value) => percent with { Disk = value });
        Choice(Loc.T("Síť"), "network", SharePercentHelp, percent => percent.Network, (percent, value) => percent with { Network = value });
        menu.Items.Add(values);
        return menu;
    }

    /// <summary>
    /// Makes a column as wide as its heading (the title with room for the sort arrow, and the total above it) and the cells of the rows
    /// on screen need. Rows that are scrolled away are not measured; recycled containers show no item and are skipped.
    /// </summary>
    internal void AutoFit(int id)
    {
        var (column, title, total) = captions[id];
        double heading = Math.Max(TextWidth(column.Title + " ↓", UiTypography.Font, title.FontSize), TextWidth(total.Text, UiTypography.Font, total.FontSize, true)) + 12;
        double cells = 0;
        if (list.ItemsPanelRoot is { } panel)
            foreach (var container in panel.Children)
                if (list.ItemFromContainer(container) is ProcessSlot slot) cells = Math.Max(cells, CellWidth(slot.Row, id));
        Columns.Fit(id, heading, cells);
    }

    /// <summary>Width a cell needs for its whole text: the text, 12 DIP kept free on its right and, in the name cell, the tree indent, the branch arrow and the icon.</summary>
    private static double CellWidth(ProcessRow row, int id)
    {
        string text = row.CellText(id);
        return text.Length == 0 ? 0 : TextWidth(text, ProcessColumns.IsMono(id) ? UiTypography.Mono : UiTypography.Font, 12) + (id == 0 ? row.Indent.Left + 14 + 6 + 18 + 6 + 12 : 12);
    }

    /// <summary>Width of one line of text, measured on a block that is never shown.</summary>
    private static double TextWidth(string text, FontFamily font, double size, bool bold = false)
    {
        if (text.Length == 0) return 0;
        probe ??= new TextBlock();
        probe.FontFamily = font; probe.FontSize = size; probe.FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal; probe.Text = text;
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static string MemoryPercentHelp => Loc.T("Procenta fyzické paměti počítače.");
    private static string SharePercentHelp => Loc.T("Podíl procesu na součtu téže hodnoty u všech procesů v daném okamžiku, ne podíl kapacity disku nebo linky.");

    internal string HeadingText(int id) => captions[id].Title.Text;

    /// <summary>Shows the system-wide value above a resource column's name; the text and the accessible name are written only when it changes.</summary>
    internal void SetTotal(int id, string text)
    {
        var (column, _, total) = captions[id];
        if (total.Text == text) return;
        total.Text = text; AutomationProperties.SetName(headings[id], HeadingName(column));
    }

    private string HeadingName(ProcessColumn column)
    {
        string total = captions[column.Id].Total.Text;
        return column.Title + (total.Length > 0 ? ", " + total : "") + (column.Id is >= 2 and <= 7 ? branchValues ? Loc.T(", proces s potomky") : Loc.T(", vlastní hodnoty") : "")
            + (column.Id == sortColumn && held ? Loc.T(", pořadí přidrženo") : "")
            + (column.Id == sortColumn ? descending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : Loc.T(", seřadit"));
    }

    public void SetSort(int id, bool reverse)
    {
        sortColumn = id; descending = reverse;
        UpdateHeadings();
    }

    /// <summary>What follows the title of a heading: nothing, the sort arrow, or the pause mark while the order is held.</summary>
    internal static string SortMark(bool sorted, bool held, bool descending) => !sorted ? "" : held ? HeldMark : descending ? " ↓" : " ↑";

    /// <summary>Swaps the sort arrow of the sorted column for the pause mark while the row order is held, and back; only that heading is rewritten.</summary>
    internal void SetHeld(bool value)
    {
        if (held == value) return;
        held = value;
        if (!captions.TryGetValue(sortColumn, out var sorted)) return;
        sorted.Title.Text = sorted.Column.Title + SortMark(true, held, descending);
        AutomationProperties.SetName(headings[sortColumn], HeadingName(sorted.Column));
    }

    internal void SetBranchValues(bool value)
    {
        if (branchValues == value) return;
        branchValues = value; UpdateHeadings();
    }

    private void UpdateHeadings()
    {
        foreach (var column in Columns.Items) {
            var button = headings[column.Id];
            bool metric = column.Id is >= 2 and <= 7;
            string caption = column.Title + SortMark(column.Id == sortColumn, held, descending);
            if (captions[column.Id].Title.Text != caption) captions[column.Id].Title.Text = caption;
            AutomationProperties.SetName(button, HeadingName(column));
            string help = Loc.T("Kliknutím seřadit, přetažením přesunout. Pravé tlačítko otevře další volby.");
            string? total = column.Id switch {
                2 => Loc.T("Nad názvem je celkové vytížení procesoru."), 3 or 4 or 11 => Loc.T("Nad názvem je obsazená část fyzické paměti."),
                5 => Loc.T("Nad názvem je součet čtení všech disků."), 6 => Loc.T("Nad názvem je součet zápisu všech disků."),
                7 => Loc.T("Nad názvem je příjem a odesílání nejvytíženějšího připojeného adaptéru."),
                10 => Loc.T("Nad názvem je vytížení nejvytíženějšího grafického adaptéru."), _ => null
            };
            if (total is not null) help += " " + total;
            if (Columns.Percent.Memory && column.Id is 3 or 4 or 11) help += " " + MemoryPercentHelp;
            if (Columns.Percent.Disk && column.Id is 5 or 6 || Columns.Percent.Network && column.Id == 7) help += " " + SharePercentHelp;
            if (metric) help += " " + (branchValues ? Loc.T("Hodnoty procesu a ověřených potomků; chybějící údaje jsou označené.") : Loc.T("Vlastní hodnota procesu bez potomků."));
            if (branchValues && column.Id == 3) help += " " + Loc.T("Sdílené stránky RAM se mohou započítat opakovaně.");
            if (column.Id is 5 or 6) help += " " + ProcessNetwork.IoHelp;
            if (column.Id == 7) help += " " + ProcessNetwork.Help;
            if (column.Id == 10) help += " " + Loc.T("Nejvytíženější engine GPU procesu, jak ho počítá Správce úloh Windows; bez čítačů GPU ve Windows ukazuje pomlčku.");
            if (column.Id == 11) help += " " + Loc.T("Soukromá pracovní sada: paměť RAM, kterou proces nesdílí s jinými, jako sloupec Paměť ve Správci úloh Windows. Soukromá paměť je potvrzená velikost včetně stránek mimo RAM.");
            if (column.Id is ProcessColumns.IoPriority or ProcessColumns.MemoryPriority) help += " " + ProcessPriorities.Help(column.Id);
            else if (column.Id >= ProcessColumns.FirstMeasured) help += " " + ProcessEnergy.Help(column.Id);
            else if (column.Id >= ProcessColumns.FirstQueried) help += " " + Loc.T("Čte se na pozadí, jen když je sloupec zobrazený; u procesu, který Windows nedovolí otevřít, ukazuje pomlčku.");
            ToolTipService.SetToolTip(button, help);
        }
    }

    private void Apply()
    {
        content.Width = Columns.LayoutWidth;
        Columns.Apply(header);
        if (shownPercent != Columns.Percent) { shownPercent = Columns.Percent; UpdateHeadings(); }
        string? hiddenSort = Columns.Items.FirstOrDefault(column => column.Id == sortColumn && !column.Visible)?.Title;
        AutomationProperties.SetHelpText(this, hiddenSort is null ? "" : descending ? Loc.F("Řazeno podle skrytého sloupce {0} sestupně", hiddenSort) : Loc.F("Řazeno podle skrytého sloupce {0} vzestupně", hiddenSort));
    }
}

public sealed partial class ProcessRowGrid : Grid
{
    // The network, thread, handle, GPU and Details-tab cells are created here so the shared row template stays unchanged.
    private const int NetworkColumn = 7;
    // Cells of these columns sit in a Border that carries the heat-map tint.
    private static readonly int[] HeatColumns = [2, 3, 4, 5, 6, 7, 10, 11];
    private readonly byte[] heatSteps = new byte[HeatColumns.Length];
    private TextBlock? network, threads, handles, gpu;
    private TextBlock[] extra = [];
    // Value cells by column id and one bit per column whose cell is drawn muted because it shows zero or no value.
    private TextBlock?[] valueCells = [];
    private ulong quietCells;
    /// <summary>Text of a value cell, whether it is a plain text or a tinted one.</summary>
    internal static string? CellText(UIElement cell) => (cell as TextBlock ?? (cell as Border)?.Child as TextBlock)?.Text;
    private ProcessSlot? slot;
    private ProcessRow? row;
    private ProcessColumns? columns;
    private bool subscribed, unloadCheckQueued, contrast = Appearance.IsHighContrast;
    internal bool ColumnsSubscribed => subscribed;
    internal int LoadCount { get; private set; }
    internal int UnloadCount { get; private set; }
    internal int AttachCount { get; private set; }
    internal int DetachCount { get; private set; }
    internal int ApplyCount { get; private set; }
    internal int LastAppliedRevision { get; private set; } = -1;
    internal int[] LastAppliedPositions { get; private set; } = [];
    public ProcessColumns? Columns {
        get => columns;
        set {
            if (ReferenceEquals(columns, value)) return;
            Detach(); columns = value;
            if (IsLoaded) Attach();
            Apply();
        }
    }

    public ProcessRowGrid()
    {
        Height = ProcessTable.RowHeight;
        Loaded += (_, _) => { ++LoadCount; Attach(); Apply(); BindNetwork(); };
        Unloaded += (_, _) => { ++UnloadCount; CheckAfterUnload(); };
        DataContextChanged += (_, _) => BindNetwork();
    }
    // Recycling can deliver Unloaded while the template is already loaded again.
    private void CheckAfterUnload()
    {
        if (unloadCheckQueued) return;
        unloadCheckQueued = true;
        if (!DispatcherQueue.TryEnqueue(() => {
            unloadCheckQueued = false;
            if (IsLoaded) { Attach(); Apply(); } else Detach();
            BindNetwork();
        })) { unloadCheckQueued = false; Detach(); BindNetwork(); }
    }
    private void BindNetwork()
    {
        // The template binds the slot to the name cell with x:Bind; DataContext is not guaranteed to carry it.
        // A recycled container can keep an earlier slot as DataContext, so the name cell decides.
        var nextSlot = IsLoaded && network is not null
            ? (Children.Count > 0 ? (Children[0] as ProcessNameCell)?.Slot : null) ?? DataContext as ProcessSlot : null;
        if (!ReferenceEquals(slot, nextSlot)) {
            if (slot is not null) slot.PropertyChanged -= SlotChanged;
            slot = nextSlot;
            if (slot is not null) slot.PropertyChanged += SlotChanged;
        }
        var nextRow = slot?.Row;
        if (!ReferenceEquals(row, nextRow)) {
            if (row is not null) row.PropertyChanged -= RowChanged;
            row = nextRow;
            if (row is not null) row.PropertyChanged += RowChanged;
        }
        UpdateNetwork(); MuteBound(null);
    }
    internal void NameSlotChanged() => BindNetwork();
    private void SlotChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(ProcessSlot.Row)) BindNetwork();
    }
    private void RowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(ProcessRow.TableNetworkText) or nameof(ProcessRow.Threads)
            or nameof(ProcessRow.Handles) or nameof(ProcessRow.GpuText) or ProcessRow.ExtraColumnsProperty) UpdateNetwork();
        else { UpdateHeat(); MuteBound(args.PropertyName); }
        if (string.IsNullOrEmpty(args.PropertyName)) MuteBound(null);
    }
    /// <summary>Mutes the template's CPU, memory and I/O cells; with a property name only the cell bound to that property is looked at.</summary>
    private void MuteBound(string? property)
    {
        if (network is null) return;
        switch (property) {
            case nameof(ProcessRow.TableCpuText): Mute(2, row?.TableCpuText); break;
            case nameof(ProcessRow.TableWorkingText): Mute(3, row?.TableWorkingText); break;
            case nameof(ProcessRow.TablePrivateText): Mute(4, row?.TablePrivateText); break;
            case nameof(ProcessRow.TableReadText): Mute(5, row?.TableReadText); break;
            case nameof(ProcessRow.TableWriteText): Mute(6, row?.TableWriteText); break;
            case null:
                Mute(2, row?.TableCpuText); Mute(3, row?.TableWorkingText); Mute(4, row?.TablePrivateText);
                Mute(5, row?.TableReadText); Mute(6, row?.TableWriteText); break;
        }
    }
    /// <summary>Draws a value cell muted while it shows zero or no value; the colour is written only when that state flips.</summary>
    private void Mute(int id, string? text)
    {
        if (valueCells[id] is not { } cell) return;
        bool muted = text is not null && !Appearance.IsHighContrast && QuietValue.Is(text);
        ulong bit = 1UL << id;
        if ((quietCells & bit) != 0 == muted) return;
        quietCells ^= bit; QuietValue.Apply(cell, muted);
    }
    /// <summary>True when the cell of this column is currently drawn muted.</summary>
    internal bool Muted(int id) => (quietCells & 1UL << id) != 0;
    // Eight comparisons per change; a brush from the shared set is assigned only when a cell moves to another step.
    private void UpdateHeat()
    {
        if (network is null) return;
        bool on = columns?.HeatMap == true && row is not null;
        for (int i = 0; i < HeatColumns.Length; ++i) {
            int step = on ? row!.HeatStep(HeatColumns[i]) : 0;
            if (heatSteps[i] == step) continue;
            heatSteps[i] = (byte)step; ((Border)Children[HeatColumns[i]]).Background = ThemePalette.Heat(step);
        }
    }
    private void UpdateNetwork()
    {
        if (network is null) return;
        UpdateHeat();
        string text = row?.TableNetworkText ?? "";
        if (network.Text != text) network.Text = text;
        Mute(NetworkColumn, text);
        text = row?.ThreadsText ?? ""; if (threads!.Text != text) threads.Text = text;
        Mute(8, text);
        text = row?.HandlesText ?? ""; if (handles!.Text != text) handles.Text = text;
        Mute(9, text);
        text = row?.GpuText ?? ""; if (gpu!.Text != text) gpu.Text = text;
        Mute(10, text);
        for (int i = 0; i < extra.Length; ++i) {
            text = row?.ExtraText(ProcessColumns.FirstExtra + i) ?? "";
            if (extra[i].Text != text) extra[i].Text = text;
            Mute(ProcessColumns.FirstExtra + i, text);
        }
    }
    private void Attach()
    {
        if (subscribed || columns is null) return;
        columns.Changed += Apply; subscribed = true; ++AttachCount;
    }
    private void Detach()
    {
        if (subscribed && columns is not null) { columns.Changed -= Apply; ++DetachCount; }
        subscribed = false;
    }
    private void Apply()
    {
        if (columns is null || Children.Count == 0) return;
        if (contrast != Appearance.IsHighContrast) { contrast = Appearance.IsHighContrast; (Children[0] as ProcessNameCell)?.RefreshLabel(); UpdateNetwork(); MuteBound(null); }
        if (network is null && Children.Count == NetworkColumn && columns.Items.Count > ProcessColumns.FirstExtra) {
            TextBlock Cell(bool text = false, bool heat = false) {
                // A text cell stretches so its right edge still meets the heading's; the text itself starts on the left.
                var cell = new TextBlock { FontFamily = UiTypography.Font, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = text ? HorizontalAlignment.Stretch : HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                Children.Add(heat ? new Border { Child = cell } : cell); return cell;
            }
            network = Cell(heat: true); threads = Cell(); handles = Cell(); gpu = Cell(heat: true);
            extra = new TextBlock[columns.Items.Count - ProcessColumns.FirstExtra];
            for (int i = 0; i < extra.Length; ++i) {
                extra[i] = Cell(ProcessColumns.IsText(ProcessColumns.FirstExtra + i), i == 0);
                if (ProcessColumns.IsMono(ProcessColumns.FirstExtra + i)) extra[i].FontFamily = UiTypography.Mono;
            }
            valueCells = new TextBlock?[columns.Items.Count];
            for (int id = 2; id < valueCells.Length; ++id) {
                if (!ProcessColumns.IsQuantity(id)) continue;
                valueCells[id] = id < NetworkColumn ? (Children[id] as Border)?.Child as TextBlock : id switch { NetworkColumn => network, 8 => threads, 9 => handles, 10 => gpu, _ => extra[id - ProcessColumns.FirstExtra] };
            }
            BindNetwork();
        }
        UpdateHeat();
        Width = columns.LayoutWidth;
        if (Children.Count != columns.Items.Count) {
            if (IsLoaded) throw new InvalidOperationException("Procesní řádek nemá všechny buňky sdílených sloupců.");
            return;
        }
        columns.Apply(this);
        ++ApplyCount; LastAppliedRevision = columns.Revision;
        if (LastAppliedPositions.Length != columns.Items.Count) LastAppliedPositions = new int[columns.Items.Count];
        foreach (var column in columns.Items) LastAppliedPositions[column.Id] = GetColumn((FrameworkElement)Children[column.Id]);
    }
}

public sealed partial class ProcessNameCell : Grid
{
    private readonly TextBlock name = new() { FontFamily = UiTypography.Font, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    // The description and the file name are two runs of one line, so trimming drops the file name first and the description after it.
    // The third run is the sign of a leak report, which has a colour of its own.
    private readonly Microsoft.UI.Xaml.Documents.Run described = new(), file = new(), leak = new(), found = new();
    private bool fileMuted, leakTinted, foundMuted;
    private readonly ProcessIconView icon = new() { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
    private readonly RotateTransform rotation = new() { CenterX = 6, CenterY = 6 };
    private readonly Button branch = new() { Width = 14, Height = 24, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
        BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
    private ProcessSlot? slot;
    private ProcessRow? row;
    private bool subscribed, unloadCheckQueued;
    public ProcessSlot? Slot {
        get => slot;
        set {
            if (ReferenceEquals(slot, value)) return;
            Detach(); slot = value; RefreshRow();
            (Parent as ProcessRowGrid)?.NameSlotChanged();
        }
    }
    internal ProcessRow? Row => row;
    internal Button Branch => branch;
    internal ProcessIconView Icon => icon;
    internal TextBlock NameLabel => name;
    /// <summary>Whole text of the label: the description, when one is shown, the file name with its state and the leak sign.</summary>
    internal string LabelText => described.Text + file.Text + leak.Text;
    /// <summary>Applies the name mode and the high contrast state again; the row calls it when the appearance changes.</summary>
    internal void RefreshLabel() { UpdateLabel(); UpdateNote(); }

    public ProcessNameCell()
    {
        name.Inlines.Add(described); name.Inlines.Add(file); name.Inlines.Add(leak); name.Inlines.Add(found);
        ColumnSpacing = 6; VerticalAlignment = VerticalAlignment.Center;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        ColumnDefinitions.Add(new ColumnDefinition());
        branch.Content = new Polyline { Points = new PointCollection { new Point(3, 2), new Point(7, 6), new Point(3, 10) },
            Width = 12, Height = 12, Stroke = Display.Brush(0x95a4ad), StrokeThickness = 1.4, RenderTransform = rotation };
        branch.Click += (_, _) => { if (row is { HasChildren: true, Ended: false } current) slot?.ToggleBranch?.Invoke(current); };
        branch.DoubleTapped += (_, args) => args.Handled = true;
        Children.Add(branch); Children.Add(icon); Children.Add(name); SetColumn(icon, 1); SetColumn(name, 2);
        Loaded += (_, _) => { Detach(); RefreshRow(); };
        Unloaded += (_, _) => CheckAfterUnload();
        SizeChanged += (_, args) => Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
    }

    private void CheckAfterUnload()
    {
        if (unloadCheckQueued) return;
        unloadCheckQueued = true;
        if (!DispatcherQueue.TryEnqueue(() => {
            unloadCheckQueued = false;
            if (IsLoaded) { Detach(); RefreshRow(); } else Detach();
        })) { unloadCheckQueued = false; Detach(); }
    }

    private void Attach()
    {
        if (subscribed || slot is null) return;
        slot.PropertyChanged += SlotChanged;
        if (row is not null) row.PropertyChanged += Changed;
        subscribed = true;
    }
    private void Detach()
    {
        if (subscribed) {
            if (slot is not null) slot.PropertyChanged -= SlotChanged;
            if (row is not null) row.PropertyChanged -= Changed;
        }
        subscribed = false;
    }
    private void SlotChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!string.IsNullOrEmpty(args.PropertyName) && args.PropertyName != nameof(ProcessSlot.Row)) return;
        Detach(); RefreshRow();
    }
    private void RefreshRow()
    {
        row = slot?.Row; icon.Row = row;
        if (IsLoaded) Attach();
        Update();
    }
    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName) {
            case nameof(ProcessRow.Indent): UpdateIndent(); break;
            case nameof(ProcessRow.DisplayName): UpdateLabel(); UpdateNote(); break;
            case nameof(ProcessRow.Note): UpdateNote(); break;
            case nameof(ProcessRow.SearchSign): UpdateLabel(); UpdateNote(); break;
            case null or "": Update(); break;
        }
    }
    private void Update() { UpdateIndent(); UpdateLabel(); UpdateNote(); }

    // Every write is skipped when equal: a property write invalidates layout even if the value is unchanged.
    private void UpdateIndent()
    {
        var indent = row?.Indent ?? new Thickness(0);
        if (Margin.Left != indent.Left) Margin = indent;
    }
    private void UpdateLabel()
    {
        string lead = row?.Description ?? "", text = row is null ? "" : lead.Length > 0 ? ProcessNames.Gap + row.Name + row.StatusSuffix : row.Name + row.StatusSuffix;
        if (described.Text != lead) described.Text = lead;
        if (file.Text != text) file.Text = text;
        // High contrast keeps the system text colour, which a selected row replaces with its own.
        bool muted = lead.Length > 0 && !Appearance.IsHighContrast;
        if (fileMuted != muted) {
            fileMuted = muted;
            if (muted) file.Foreground = Display.Brush(0x95a4ad); else file.ClearValue(Microsoft.UI.Xaml.Documents.TextElement.ForegroundProperty);
        }
        string sign = row?.LeakSign ?? "";
        if (leak.Text != sign) leak.Text = sign;
        bool tinted = sign.Length > 0 && !Appearance.IsHighContrast;
        if (leakTinted != tinted) {
            leakTinted = tinted;
            if (tinted) leak.Foreground = Display.Brush(0xedc08b); else leak.ClearValue(Microsoft.UI.Xaml.Documents.TextElement.ForegroundProperty);
        }
        string reason = row?.SearchSign ?? "";
        if (found.Text != reason) found.Text = reason;
        bool dim = reason.Length > 0 && !Appearance.IsHighContrast;
        if (foundMuted != dim) {
            foundMuted = dim;
            if (dim) found.Foreground = Display.Brush(0x95a4ad); else found.ClearValue(Microsoft.UI.Xaml.Documents.TextElement.ForegroundProperty);
        }
        // Only rows on screen ask for their description; the read itself runs off the UI thread.
        if (row is { Queried: null, Ended: false } && ProcessNames.Mode == ProcessNameMode.Description) ProcessQueries.Want(row.Key);
        double opacity = row?.HasChildren == true ? 1 : 0;
        if (branch.Opacity != opacity) branch.Opacity = opacity;
        bool enabled = row is { HasChildren: true, Ended: false };
        if (branch.IsEnabled != enabled) branch.IsEnabled = enabled;
        if (branch.IsHitTestVisible != enabled) branch.IsHitTestVisible = enabled;
        var exposure = row?.HasChildren == true ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw;
        if (AutomationProperties.GetAccessibilityView(branch) != exposure) AutomationProperties.SetAccessibilityView(branch, exposure);
        double angle = row?.Collapsed == true ? 0 : 90;
        if (rotation.Angle != angle) rotation.Angle = angle;
        string label = row?.Collapsed == true ? Loc.F("Rozbalit {0}", row.Name) : Loc.F("Sbalit {0}", row?.Name);
        if (AutomationProperties.GetName(branch) != label) AutomationProperties.SetName(branch, label);
    }
    private void UpdateNote()
    {
        string? note = row?.NameTip;
        if (!Equals(ToolTipService.GetToolTip(this), note)) ToolTipService.SetToolTip(this, note);
    }
}

internal sealed partial class ColumnResizeArea : Grid
{
    public ColumnResizeArea() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
}
