using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly Grid consumerCards = new() { ColumnSpacing = 10, RowSpacing = 3 };
    private readonly TextBlock consumerCaption = Label("", 11, 0x95a4ad);
    private readonly List<PerformanceConsumerCard> consumerItems = [];
    private (bool Stacked, int Count)? consumerLayout;

    private sealed class PerformanceConsumerCard
    {
        internal readonly Button Button = MainWindow.Button("");
        internal readonly TextBlock Title = Label("", 12, 0xe9eef0), Value = Label("", 12, 0xe9eef0);
        private readonly Border icon = new() { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        private readonly int index;
        private uint? color;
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
            if (color != nextColor) { icon.Child = UiIcon.Create("application", nextColor, 18); color = nextColor; }
        }

        internal ProcessRow? Current(MonitorModel source) => boundRow is { } row && Key == row.Key && source.IsCurrent(row) ? row : null;
    }

    private void RefreshConsumers(bool cpu, bool memory, uint color, bool disk = false, bool network = false, ResourceRow? resource = null)
    {
        // Sockets name the interface a process talks through; without them the list covers every interface.
        // Per-disk attribution exists only in the ETW capture; without it the list covers every disk.
        var perDisk = disk && resource is not null && resource.HardwareFacts.TryGetValue("Číslo disku", out string? diskNumber) && uint.TryParse(diskNumber, out uint number)
            ? model.TopDiskConsumers(number) : null;
        var owners = network && resource is not null && ulong.TryParse(resource.Id.AsSpan(resource.Id.IndexOf(':') + 1), out ulong luid) ? ProcessSockets.Owners(luid) : null;
        var pinned = PinnedScope();
        if (pinned is null && pastConsumers is not null) { pastConsumers = null; pastConsumersReader.Stop(); }
        var visibility = cpu || memory || disk || network ? Visibility.Visible : Visibility.Collapsed;
        if (consumers.Visibility != visibility) consumers.Visibility = visibility;
        if (!cpu && !memory && !disk && !network) {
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
            consumers.Children.Add(consumerCaption); consumers.Children.Add(consumerCards);
        }
        if (pinned is { } scope) { ShowPastConsumers(scope, memory ? HistoryProcessLines.ColumnMemory : disk ? HistoryProcessLines.ColumnDisk : network ? HistoryProcessLines.ColumnNetwork : HistoryProcessLines.ColumnCpu, color); return; }
        RefreshTimelineSelection(null, "", null);
        consumerCaption.Visibility = Visibility.Visible;
        SetConsumerText(consumerCaption, network ? (owners is null ? Loc.T("Procesy podle sítě") : Loc.T("Procesy podle sítě na tomto rozhraní")) + (model.NetworkAvailable ? "" : " · " + Loc.T("čekám na první data"))
            : disk ? perDisk is null ? Loc.T("Procesy podle I/O · všechny disky dohromady") : Loc.T("Procesy podle čtení a zápisu na tomto disku") : memory ? Loc.T("Procesy podle paměti") : Loc.T("Procesy podle CPU"));
        string captionHelp = network ? ProcessNetwork.Help + (owners is null ? "" : "\n" + Loc.T("K rozhraní patří proces, který má spojení TCP nebo UDP z jeho adresy. Proces, který má jen sokety na všech adresách, se řadí k rozhraní s výchozí trasou. Rychlost je za celý proces; ≤ znamená, že proces má spojení i přes jiné rozhraní.")) : disk ? perDisk is null ? ProcessNetwork.IoHelp + " " + Loc.T("Rozdělení po discích měří Windows jen pro aplikaci spuštěnou jako správce.")
                : ProcessNetwork.DiskCaptureHelp
            : memory ? Loc.T("Pracovní sada včetně sdílených stránek") : "";
        if (ToolTipService.GetToolTip(consumerCaption) as string != captionHelp) ToolTipService.SetToolTip(consumerCaption, captionHelp.Length == 0 ? null : captionHelp);
        var rows = (network ? model.TopNetworkConsumers(owners) : perDisk is not null ? perDisk.Select(item => item.Row) : disk ? model.TopDiskConsumers() : model.TopConsumers(memory)).ToArray();
        Func<ProcessRow, string> value = network ? row => (owners is not null && ProcessSockets.Shared(row.Key.Pid) ? "≤ " : "") + (row.NetworkRate!.Value is { Split: true } rate
                ? "↓ " + ProcessNetworkRate.Text(rate.ReceivedPerSecond) + "  ↑ " + ProcessNetworkRate.Text(rate.SentPerSecond) : "↕ " + ProcessNetworkRate.Text(row.NetworkRate.Value.PerSecond))
            : perDisk is not null ? row => Display.MegabytesPerSecond(perDisk.First(item => ReferenceEquals(item.Row, row)).BytesPerSecond)
            : disk ? row => Display.MegabytesPerSecond(row.ReadIo.Value + row.WriteIo.Value)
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
        consumerCaption.Visibility = Visibility.Collapsed;
        if (ToolTipService.GetToolTip(timelineSelection) as string != source) ToolTipService.SetToolTip(timelineSelection, source);
        ArrangeConsumers(lines.Length);
        for (int i = 0; i < consumerItems.Count; ++i) {
            var line = i < lines.Length ? lines[i] : null;
            consumerItems[i].Update(line, line is null ? "" : PastConsumers.Text(line, column), line is not null && model.Processes.Any(row => row.Key == line.Key && !row.Ended), color);
        }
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

    private static void SetConsumerText(TextBlock label, string text) { if (label.Text != text) label.Text = text; }
}
