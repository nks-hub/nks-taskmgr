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
    private readonly Dictionary<int, Button> headings = [];
    private int? draggedColumn;
    private int sortColumn;
    private bool descending, branchValues;
    public ProcessColumns Columns { get; } = new();
    internal Grid Header => header;
    internal ScrollViewer HorizontalScroll => scroll;

    public ProcessTable(ListView rows, Action<int> sort)
    {
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        content.RowDefinitions.Add(new RowDefinition());
        // ProcessColumns.Apply finds a heading by its id, so the cells are added in id order rather than display order.
        foreach (var column in Columns.Items.OrderBy(column => column.Id)) {
            var cell = new Grid();
            var button = new Button {
                Content = column.Title, FontSize = 11, FontFamily = UiTypography.Font, Height = 29, MinHeight = 0, Padding = new Thickness(0, 0, 12, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = column.Id == 0 || ProcessColumns.IsText(column.Id) ? HorizontalAlignment.Left : HorizontalAlignment.Right,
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
            grip.DragStarted += (_, _) => { initial = Columns.WidthOf(column.Id); delta = 0; };
            grip.DragDelta += (_, args) => { delta += args.HorizontalChange; Columns.Resize(column.Id, initial + delta); };
            cell.Children.Add(area); header.Children.Add(cell);
        }
        content.Children.Add(header); Grid.SetRow(rows, 1); content.Children.Add(rows);
        ScrollViewer.SetHorizontalScrollBarVisibility(rows, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollMode(rows, ScrollMode.Disabled);
        scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, args) => Columns.SetViewport(args.NewSize.Width);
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
        return menu;
    }

    public void SetSort(int id, bool reverse)
    {
        sortColumn = id; descending = reverse;
        UpdateHeadings();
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
            string scope = metric ? branchValues ? Loc.T(", proces s potomky") : Loc.T(", vlastní hodnoty") : "";
            button.Content = column.Title + (column.Id == sortColumn ? descending ? " ↓" : " ↑" : "");
            AutomationProperties.SetName(button, column.Title + scope
                + (column.Id == sortColumn ? descending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : Loc.T(", seřadit")));
            string help = Loc.T("Kliknutím seřadit, přetažením přesunout. Pravé tlačítko otevře další volby.");
            if (metric) help += " " + (branchValues ? Loc.T("Hodnoty procesu a ověřených potomků; chybějící údaje jsou označené.") : Loc.T("Vlastní hodnota procesu bez potomků."));
            if (branchValues && column.Id == 3) help += " " + Loc.T("Sdílené stránky RAM se mohou započítat opakovaně.");
            if (column.Id is 5 or 6) help += " " + ProcessNetwork.IoHelp;
            if (column.Id == 7) help += " " + ProcessNetwork.Help;
            if (column.Id == 10) help += " " + Loc.T("Nejvytíženější engine GPU procesu, jak ho počítá Správce úloh Windows; bez čítačů GPU ve Windows ukazuje pomlčku.");
            if (column.Id == 11) help += " " + Loc.T("Soukromá pracovní sada: paměť RAM, kterou proces nesdílí s jinými, jako sloupec Paměť ve Správci úloh Windows. Soukromá paměť je potvrzená velikost včetně stránek mimo RAM.");
            if (column.Id >= ProcessColumns.FirstMeasured) help += " " + ProcessEnergy.Help(column.Id);
            else if (column.Id >= ProcessColumns.FirstQueried) help += " " + Loc.T("Čte se na pozadí, jen když je sloupec zobrazený; u procesu, který Windows nedovolí otevřít, ukazuje pomlčku.");
            ToolTipService.SetToolTip(button, help);
        }
    }

    private void Apply()
    {
        content.Width = Columns.LayoutWidth;
        Columns.Apply(header);
        string? hiddenSort = Columns.Items.FirstOrDefault(column => column.Id == sortColumn && !column.Visible)?.Title;
        AutomationProperties.SetHelpText(this, hiddenSort is null ? "" : descending ? Loc.F("Řazeno podle skrytého sloupce {0} sestupně", hiddenSort) : Loc.F("Řazeno podle skrytého sloupce {0} vzestupně", hiddenSort));
    }
}

public sealed partial class ProcessRowGrid : Grid
{
    // The network, thread, handle, GPU and Details-tab cells are created here so the shared row template stays unchanged.
    private const int NetworkColumn = 7;
    private TextBlock? network, threads, handles, gpu;
    private TextBlock[] extra = [];
    private ProcessSlot? slot;
    private ProcessRow? row;
    private ProcessColumns? columns;
    private bool subscribed, unloadCheckQueued;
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
        UpdateNetwork();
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
    }
    private void UpdateNetwork()
    {
        if (network is null) return;
        string text = row?.TableNetworkText ?? "";
        if (network.Text != text) network.Text = text;
        text = row?.ThreadsText ?? ""; if (threads!.Text != text) threads.Text = text;
        text = row?.HandlesText ?? ""; if (handles!.Text != text) handles.Text = text;
        text = row?.GpuText ?? ""; if (gpu!.Text != text) gpu.Text = text;
        for (int i = 0; i < extra.Length; ++i) {
            text = row?.ExtraText(ProcessColumns.FirstExtra + i) ?? "";
            if (extra[i].Text != text) extra[i].Text = text;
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
        if (network is null && Children.Count == NetworkColumn && columns.Items.Count > ProcessColumns.FirstExtra) {
            TextBlock Cell(bool text = false) {
                // A text cell stretches so its right edge still meets the heading's; the text itself starts on the left.
                var cell = new TextBlock { FontFamily = UiTypography.Font, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = text ? HorizontalAlignment.Stretch : HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                Children.Add(cell); return cell;
            }
            network = Cell(); threads = Cell(); handles = Cell(); gpu = Cell();
            extra = new TextBlock[columns.Items.Count - ProcessColumns.FirstExtra];
            for (int i = 0; i < extra.Length; ++i) extra[i] = Cell(ProcessColumns.IsText(ProcessColumns.FirstExtra + i));
            BindNetwork();
        }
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

    public ProcessNameCell()
    {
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
            case nameof(ProcessRow.DisplayName): UpdateLabel(); break;
            case nameof(ProcessRow.Note): UpdateNote(); break;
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
        string text = row is null ? "" : row.Name + row.StatusSuffix;
        if (name.Text != text) name.Text = text;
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
        string? note = row?.Note;
        if (!Equals(ToolTipService.GetToolTip(this), note)) ToolTipService.SetToolTip(this, note);
    }
}

internal sealed partial class ColumnResizeArea : Grid
{
    public ColumnResizeArea() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
}
