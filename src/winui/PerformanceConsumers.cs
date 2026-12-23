using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly Grid consumerCards = new() { ColumnSpacing = 10, RowSpacing = 3 };
    private readonly TextBlock consumerCaption = Label("", 11, 0x95a4ad);
    private readonly HyperlinkButton consumerCaptionLink = new() { Padding = new Thickness(0), MinHeight = 0, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly List<PerformanceConsumerCard> consumerItems = [];
    private (bool Stacked, int Count)? consumerLayout;

    private sealed class PerformanceConsumerCard
    {
        internal readonly Button Button = MainWindow.Button("");
        internal readonly TextBlock Title = Label("", 12, 0xe9eef0), Value = Label("", 12, 0xe9eef0);
        private readonly ProcessIconView icon = new() { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        private readonly int index;
        private ProcessRow? boundRow;
        internal ProcessKey? Key { get; private set; }
        /// <summary>True while the card shows a process of a pinned time, which can have ended since.</summary>
        internal bool Past { get; private set; }

        internal PerformanceConsumerCard(int index, Action<PerformanceConsumerCard> clicked)
        {
            this.index = index;
            var content = new Grid { ColumnSpacing = 7 };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            content.Children.Add(icon);
            Title.VerticalAlignment = VerticalAlignment.Center; Title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(Title, 1); content.Children.Add(Title);
            Value.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(Value, 2); content.Children.Add(Value);
            Button.Content = content; Button.Height = 30; Button.Padding = new Thickness(4, 2, 4, 2);
            Button.BorderThickness = new Thickness(0); Button.CornerRadius = new CornerRadius(0); Button.Background = Display.Brush(0x171d21);
            Button.HorizontalAlignment = HorizontalAlignment.Stretch; Button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Button.Click += (_, _) => clicked(this);
            // The name of a process is as long as its author made it; the tooltip and the accessible name tell the whole of it.
            LayoutAudit.ShowsData(Button);
        }

        internal void Update(ProcessRow? row, Func<ProcessRow, string> value, uint nextColor)
        {
            boundRow = row; Past = false;
            Show(row?.Key, row?.Name ?? "", row?.PidText ?? "", row is null ? "" : value(row), "", nextColor);
        }

        /// <summary>Shows a process of a pinned time; <paramref name="running"/> says whether it still runs.</summary>
        internal void Update(HistoryProcessLine? line, string value, bool running, uint nextColor)
        {
            boundRow = null; Past = line is not null;
            Show(line?.Key, line?.NameText ?? "", line?.PidText ?? "", value, running || line is null ? "" : "\n" + Loc.T("Proces už neběží."), nextColor);
        }

        private void Show(ProcessKey? key, string name, string pid, string value, string note, uint nextColor)
        {
            Key = key;
            var visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
            if (Button.Visibility != visibility) Button.Visibility = visibility;
            if (key is null) return;
            SetConsumerText(Title, name);
            SetConsumerText(Value, value);
            string label = $"{index + 1}. {name}, PID {pid}, {value}{note}";
            if (AutomationProperties.GetName(Button) != label) { AutomationProperties.SetName(Button, label); ToolTipService.SetToolTip(Button, label); }
            icon.Identity = key;
        }

        internal ProcessRow? Current(MonitorModel source) => boundRow is { } row && Key == row.Key && source.IsCurrent(row) ? row : null;
    }

    private void RefreshConsumers(bool cpu, bool memory, uint color, bool disk = false, bool network = false, ResourceRow? resource = null, bool gpu = false)
    {
        // Sockets name the interface a process talks through; without them the list covers every interface.
        // Per-disk attribution exists only in the ETW capture; without it the list covers every disk.
        var perDisk = disk && resource is not null && resource.HardwareFacts.TryGetValue("Číslo disku", out string? diskNumber) && uint.TryParse(diskNumber, out uint number)
            ? model.TopDiskConsumers(number) : null;
        var owners = network && resource is not null && ulong.TryParse(resource.Id.AsSpan(resource.Id.IndexOf(':') + 1), out ulong luid) ? ProcessSockets.Owners(luid) : null;
        var pinned = PinnedScope();
        if (pinned is null && pastConsumers is not null) { pastConsumers = null; pastConsumersReader.Stop(); }
        var visibility = cpu || memory || disk || network || gpu ? Visibility.Visible : Visibility.Collapsed;
        if (consumers.Visibility != visibility) consumers.Visibility = visibility;
        if (!cpu && !memory && !disk && !network && !gpu) {
            if (consumers.Children.Count != 0) consumers.Children.Clear();
            RefreshTimelineSelection(pinned, "", null); return;
        }
        if (consumerItems.Count == 0) {
            for (int i = 0; i < 3; ++i) {
                var card = new PerformanceConsumerCard(i, OpenPerformanceConsumer);
                consumerItems.Add(card); consumerCards.Children.Add(card.Button);
            }
        }
        if (consumers.Children.Count == 0) {
            if (consumerCaptionLink.Content is null) {
                consumerCaptionLink.Content = consumerCaption; consumerCaptionLink.Click += (_, _) => OpenConsumersInProcesses();
                AutomationProperties.SetAutomationId(consumerCaptionLink, "performance-consumers-open");
                AutomationProperties.SetName(consumerCaptionLink, Loc.T("Otevřít Procesy seřazené podle tohoto údaje"));
            }
            consumers.Children.Add(consumerCaptionLink); consumers.Children.Add(consumerCards);
        }
        if (pinned is { } scope) {
            if (gpu) ShowPastGpu(scope); else ShowPastConsumers(scope, memory ? HistoryProcessLines.ColumnMemory : disk ? HistoryProcessLines.ColumnDisk : network ? HistoryProcessLines.ColumnNetwork : HistoryProcessLines.ColumnCpu, color);
            return;
        }
        RefreshTimelineSelection(null, "", null);
        consumerCaptionLink.Visibility = Visibility.Visible;
        SetConsumerText(consumerCaption, network ? (owners is null ? Loc.T("Procesy podle sítě") : Loc.T("Procesy podle sítě na tomto rozhraní")) + (model.NetworkAvailable ? "" : " · " + Loc.T("čekám na první data"))
            : disk ? perDisk is null ? Loc.T("Procesy podle I/O · všechny disky dohromady") : Loc.T("Procesy podle čtení a zápisu na tomto disku") : memory ? Loc.T("Procesy podle paměti")
            : gpu ? Loc.T("Procesy podle vyhrazené paměti GPU") + GpuConsumersNote() : Loc.T("Procesy podle CPU"));
        string captionHelp = network ? ProcessNetwork.Help + (owners is null ? "" : "\n" + Loc.T("K rozhraní patří proces, který má spojení TCP nebo UDP z jeho adresy. Proces, který má jen sokety na všech adresách, se řadí k rozhraní s výchozí trasou. Rychlost je za celý proces; ≤ znamená, že proces má spojení i přes jiné rozhraní.")) : disk ? perDisk is null ? ProcessNetwork.IoHelp + " " + Loc.T("Rozdělení po discích měří Windows jen pro aplikaci spuštěnou jako správce.")
                : ProcessNetwork.DiskCaptureHelp
            : memory ? Loc.T("Pracovní sada včetně sdílených stránek") : gpu ? Loc.T("Vyhrazená paměť GPU každého procesu; u víc adaptérů součet všech.") : "";
        captionHelp += (captionHelp.Length == 0 ? "" : "\n") + Loc.T("Klepnutím otevřete Procesy seřazené podle tohoto údaje.");
        if (ToolTipService.GetToolTip(consumerCaption) as string != captionHelp) ToolTipService.SetToolTip(consumerCaption, captionHelp);
        var rows = (network ? model.TopNetworkConsumers(owners) : perDisk is not null ? perDisk.Select(item => item.Row) : disk ? model.TopDiskConsumers() : gpu ? model.TopGpuConsumers() : model.TopConsumers(memory)).ToArray();
        Func<ProcessRow, string> value = network ? row => (owners is not null && ProcessSockets.Shared(row.Key.Pid) ? "≤ " : "") + (row.NetworkRate!.Value is { Split: true } rate
                ? "↓ " + ProcessNetworkRate.Text(rate.ReceivedPerSecond) + "  ↑ " + ProcessNetworkRate.Text(rate.SentPerSecond) : "↕ " + ProcessNetworkRate.Text(row.NetworkRate.Value.PerSecond))
            : perDisk is not null ? row => Display.MegabytesPerSecond(perDisk.First(item => ReferenceEquals(item.Row, row)).BytesPerSecond)
            : disk ? row => Display.MegabytesPerSecond(row.ReadIo.Value + row.WriteIo.Value)
            : gpu ? row => Display.Megabytes(row.GpuDedicated)
            : memory ? row => row.WorkingText : row => row.CpuText;
        ArrangeConsumers(rows.Length);
        for (int i = 0; i < consumerItems.Count; ++i) consumerItems[i].Update(i < rows.Length ? rows[i] : null, value, color);
    }

    /// <summary>
    /// The cards of a pinned time. Their caption is the line of the pin itself, so that the quantity, the time and the way back to the
    /// present stand in one place; the history keeps disk and network of a process as totals, which the caption says.
    /// </summary>
    private void ShowPastConsumers(HistoryScope scope, int column, uint color)
    {
        var answer = PastConsumersFor(scope, column);
        var lines = PastConsumers.Pick(answer, column);
        string caption = column switch {
            HistoryProcessLines.ColumnMemory => Loc.T("Procesy podle paměti"), HistoryProcessLines.ColumnDisk => Loc.T("Procesy podle I/O · všechny disky dohromady"),
            HistoryProcessLines.ColumnNetwork => Loc.T("Procesy podle sítě"), _ => Loc.T("Procesy podle CPU")
        };
        // Recorded, but nothing used what the graph shows: that is an answer, not a missing record.
        string source = lines.Length == 0 && answer is { Failed: false } && (answer.Rows is { Length: > 0 } || answer.Result is not null) ? Loc.T("žádný aktivní proces") : HistoryProcessLines.Source(answer, answer is null);
        RefreshTimelineSelection(scope, caption, lines.Length > 0 ? "" : source);
        consumerCaptionLink.Visibility = Visibility.Collapsed;
        if (ToolTipService.GetToolTip(timelineSelection) as string != source) ToolTipService.SetToolTip(timelineSelection, source);
        ArrangeConsumers(lines.Length);
        for (int i = 0; i < consumerItems.Count; ++i) {
            var line = i < lines.Length ? lines[i] : null;
            consumerItems[i].Update(line, line is null ? "" : PastConsumers.Text(line, column), line is not null && model.Processes.Any(row => row.Key == line.Key && !row.Ended), color);
        }
    }

    /// <summary>Why the cards of a GPU are empty, appended to their caption; nothing while they list processes.</summary>
    private string GpuConsumersNote()
    {
        if (model.TopGpuConsumers().Any()) return "";
        var reading = ProcessGpu.Latest;
        return " · " + (ProcessGpu.Unavailable || reading is { Dedicated: null } ? Loc.T("měření není dostupné") : reading is null ? Loc.T("čekám na první data") : Loc.T("žádný aktivní proces"));
    }

    /// <summary>A pinned time over a GPU: the history keeps no memory of processes on a GPU, so there are no cards and the line says so.</summary>
    private void ShowPastGpu(HistoryScope scope)
    {
        string reason = Loc.T("historie nezaznamenává paměť GPU po procesech");
        RefreshTimelineSelection(scope, Loc.T("Procesy podle vyhrazené paměti GPU"), reason);
        consumerCaptionLink.Visibility = Visibility.Collapsed;
        ArrangeConsumers(0);
        for (int i = 0; i < consumerItems.Count; ++i) consumerItems[i].Update((HistoryProcessLine?)null, "", false, 0);
    }

    private void ArrangeConsumers(int count)
    {
        bool stacked = performanceDetailWidth < 720;
        if (consumerLayout != (stacked, count)) {
            consumerCards.ColumnDefinitions.Clear(); consumerCards.RowDefinitions.Clear();
            for (int i = 0; i < count; ++i) {
                if (stacked) consumerCards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                else consumerCards.ColumnDefinitions.Add(new ColumnDefinition());
            }
            for (int i = 0; i < consumerItems.Count; ++i) {
                var button = consumerItems[i].Button;
                Grid.SetRow(button, stacked ? i : 0); Grid.SetColumn(button, stacked ? 0 : i);
            }
            consumerLayout = (stacked, count);
        }
    }

    private void OpenPerformanceConsumer(PerformanceConsumerCard card)
    {
        if (card is { Past: true, Key: { } key }) { OpenPastConsumer(key); return; }
        if (card.Current(model) is not { } row) return;
        RevealProcess(row);
    }

    /// <summary>Opens Procesy with every process listed, ranked by the quantity of the cards; a hidden column of it is switched on and named in the status line.</summary>
    private void OpenConsumersInProcesses()
    {
        if (selectedResource is not { } resource) return;
        double read = 0, write = 0;
        if (resource.Kind == ResourceKind.Disk)
            foreach (var row in model.Processes) {
                if (row.ReadIo.State == SampleState.Valid) read += row.ReadIo.Value;
                if (row.WriteIo.State == SampleState.Valid) write += row.WriteIo.Value;
            }
        int id = GraphUx.ProcessColumn(resource.Kind, read, write);
        if (id < 0) return;
        bool switchedOn = !processTable.Columns.Items.First(column => column.Id == id).Visible;
        CancelNavigationRestore();
        processQuery = ""; model.SetQuery("");
        if (model.HideSystem) model.SetHideSystem(false);
        processTable.Columns.SetVisible(id, true);
        model.RestoreProcessNavigation(ProcessMode.All, "", id, true, null);
        ShowView(DesktopView.Processes);
        CancelNavigationRestore();
        if (switchedOn) Note(Loc.F("Zapnut sloupec „{0}“, procesy jsou seřazené podle něj.", processTable.Columns.Title(id)));
    }

    private static void SetConsumerText(TextBlock label, string text) { if (label.Text != text) label.Text = text; }
}
