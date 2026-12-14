using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NksTaskMgr.Native;
using Windows.System;

namespace NksTaskMgr.WinUI;

/// <summary>The first page of Historie: the recorded resources as a graph with a selection, a strip of the whole period and the processes of the selection.</summary>
public sealed partial class MainWindow
{
    internal const string HistoryPageResourcesName = "resources", HistoryPageAppsName = "apps";
    private const long HistoryClockEveryMs = 1000, HistoryChoicesEveryMs = 120_000, HistoryInfoEveryMs = 60_000;
    private readonly Button historyPageResourcesButton = Button(Loc.T("Prostředky")), historyPageAppsButton = Button(Loc.T("Aplikace"));
    private readonly Grid historyPageResources = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel historyPageHint = new() { Orientation = Orientation.Horizontal, Spacing = 4, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 2) };
    private readonly TextBlock historyPageHintText = Label("", 11, 0xe0b04a);
    private readonly HyperlinkButton historyPageHintLink = new() { Content = Loc.T("Otevřít Nastavení → Historie"), FontSize = 11, FontFamily = UiTypography.Font, Padding = new Thickness(4, 0, 4, 0), MinHeight = 0 };
    private readonly Grid historyPageContent = new() { RowSpacing = 4 };
    private readonly StackPanel historyPageNotice = new() { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly TextBlock historyPageNoticeText = Label("", 13, 0xe9eef0);
    private readonly HyperlinkButton historyPageSettingsLink = new() { Content = Loc.T("Otevřít Nastavení → Historie"), FontSize = 12, FontFamily = UiTypography.Font, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ComboBox historyPageMetric = new() { MinWidth = 200, Height = 28, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font }, historyPagePeriod = new() { Width = 124, Height = 28, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border historyPageSwatch = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock historyPageReadout = Label("", 13, 0xe9eef0), historyPageTitle = Label("", 14, 0xe9eef0), historyPageSource = Label("", 11, 0x95a4ad);
    private readonly HistoryGraphView historyPageGraph = new();
    private readonly HistoryStripView historyPageStrip = new();
    private readonly Button historyPageNow = Button(Loc.T("Nyní")), historyPageClear = Button("✕"), historyPageMoment = Button(Loc.T("Okamžik")), historyPageStretch = Button(Loc.T("Rozsah")), historyPageEvents = Button(Loc.T("Spuštěné a ukončené")), historyPageGoTo = Button(Loc.T("Přejít na proces"));
    private readonly ListView historyPageList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0), IsTabStop = true };
    // Held for the window's lifetime: the compiled bindings of the row template live in this object.
    private readonly ProcessHistoryTemplates historyPageTemplates = new();
    private readonly List<Button> historyPageHeaders = [];
    private readonly Grid historyPageEventHeader = new() { BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(0, 0, 0, 1), Height = 26, Visibility = Visibility.Collapsed };
    private readonly ListView historyPageEventList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0), IsTabStop = true, Visibility = Visibility.Collapsed };
    private readonly Dictionary<(ProcessTimelineEntry, bool), ProcessEventRow> historyPageEventCache = [];
    private (HistoryScope Scope, int Version, int Count)? historyPageEventsFor;
    private readonly HistoryClock historyPageClock = new();
    private readonly HistoryLive historyPageLive = new();
    private HistorySeries? historyPageLiveFrom;
    private NksTaskMgr.Native.HistorySeries[] historyPageDiskSeries = [];
    private (HistoryProcessAnswer Answer, ProcessHistorySelection Selection, bool Fallback)? historyPageMemoryAnswer;
    private (HistoryScope Scope, long TimeMs, ProcessHistorySelection Selection)? historyPageMemory;
    private readonly Grid historyPageHeaderRow = new() { BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(0, 0, 0, 1), Height = 26 };
    private readonly HistoryCurve historyPageCurve = new(true), historyPageStripCurve = new(false);
    private readonly HistoryProcessReader historyPageReader = new();
    private HistoryWindow? historyPageWindow;
    private HistoryChoice[] historyPageChoices = [];
    private int historyPageTitles;
    private HistoryChoice? historyPageChoice;
    private int[] historyPagePeriods = [HistoryWindow.PeriodSeconds[0]];
    private int historyPagePeriodWanted = HistoryWindow.DefaultPeriodSeconds, historyPageSortColumn = HistoryProcessLines.ColumnCpu;
    private bool historyPageShowsResources = true, historyPageActive, historyPageBuilding, historyPageDragging, historyPageSortDescending = true, historyPageLinesDirty;
    private Task<NksTaskMgr.Native.HistorySeries[]>? historyPageSeriesRead;
    private long historyPageSeriesAtMs, historyPageInfoAtMs, historyPageClockMs;
    private long? historyPageHover;
    private HistoryPicture? historyPagePicture;
    private double historyPageScale = 100;
    private HistoryProcessAnswer? historyPageShown;
    private HistoryProcessLine[] historyPageLines = [];
    private readonly System.Collections.ObjectModel.ObservableCollection<HistoryProcessLine> historyPageRows = [];
    private static readonly GridLength[] HistoryPageColumns = [new(1, GridUnitType.Star), new(96), new(104), new(104), new(104)];

    private static long HistoryNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Builds the page: head line, graph, strip, and the table of processes under them.</summary>
    private FrameworkElement BuildHistoryResources()
    {
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            historyPageContent.RowDefinitions.Add(new RowDefinition { Height = height });
        historyPageContent.RowDefinitions[5].MinHeight = 84;

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 32 };
        historyPageReadout.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(historyPageSwatch); head.Children.Add(historyPageMetric); head.Children.Add(historyPageReadout);
        historyPageMetric.Margin = new Thickness(0);
        AutomationProperties.SetAutomationId(historyPageMetric, "history-metric"); AutomationProperties.SetName(historyPageMetric, Loc.T("Zobrazená veličina"));
        AutomationProperties.SetAutomationId(historyPageReadout, "history-readout");
        historyPageContent.Children.Add(head);

        Grid.SetRow(historyPageGraph, 1); historyPageContent.Children.Add(historyPageGraph);
        AutomationProperties.SetName(historyPageGraph, Loc.T("Graf zaznamenané veličiny. Šipky posouvají okamžik, Shift se šipkou rozšíří úsek, Enter ho přiblíží, Escape výběr zruší. Kolečko s Ctrl mění zobrazené okno."));

        var periodRow = new Grid { ColumnSpacing = 8 };
        periodRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); periodRow.ColumnDefinitions.Add(new ColumnDefinition()); periodRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        periodRow.Children.Add(historyPagePeriod); Grid.SetColumn(historyPageStrip, 1); periodRow.Children.Add(historyPageStrip);
        historyPageNow.Height = 28; historyPageNow.VerticalAlignment = VerticalAlignment.Top; historyPageNow.Visibility = Visibility.Collapsed; Grid.SetColumn(historyPageNow, 2); periodRow.Children.Add(historyPageNow);
        AutomationProperties.SetAutomationId(historyPagePeriod, "history-period"); AutomationProperties.SetName(historyPagePeriod, Loc.T("Zobrazené období"));
        AutomationProperties.SetAutomationId(historyPageNow, "history-now"); ToolTipService.SetToolTip(historyPageNow, Loc.T("Vrátí okno k aktuálnímu času"));
        AutomationProperties.SetName(historyPageNow, Loc.T("Zpět na aktuální čas"));
        Grid.SetRow(periodRow, 2); historyPageContent.Children.Add(periodRow);

        var titleRow = new Grid { ColumnSpacing = 8, Height = 30 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition()); titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleSide = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        historyPageTitle.VerticalAlignment = VerticalAlignment.Center; AutomationProperties.SetAutomationId(historyPageTitle, "history-processes-title");
        historyPageClear.Height = 26; historyPageClear.Width = 26; historyPageClear.Padding = new Thickness(0); historyPageClear.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(historyPageClear, "history-processes-clear"); AutomationProperties.SetName(historyPageClear, Loc.T("Zrušit výběr"));
        ToolTipService.SetToolTip(historyPageClear, Loc.T("Zruší výběr, procesy se ukážou pro zobrazené okno"));
        titleSide.Children.Add(historyPageTitle); titleSide.Children.Add(historyPageClear);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in new[] { historyPageMoment, historyPageStretch, historyPageEvents, historyPageGoTo }) { button.Height = 26; commands.Children.Add(button); }
        historyPageGoTo.Margin = new Thickness(8, 0, 0, 0); historyPageGoTo.IsEnabled = false;
        AutomationProperties.SetAutomationId(historyPageMoment, "history-moment"); AutomationProperties.SetAutomationId(historyPageStretch, "history-stretch"); AutomationProperties.SetAutomationId(historyPageEvents, "history-events");
        AutomationProperties.SetAutomationId(historyPageGoTo, "history-goto-process");
        ToolTipService.SetToolTip(historyPageMoment, Loc.T("Procesy jednoho okamžiku: průměr za jeden zaznamenaný snímek"));
        ToolTipService.SetToolTip(historyPageStretch, Loc.T("Procesy úseku: průměr za dobu, kdy byly zaznamenány"));
        ToolTipService.SetToolTip(historyPageEvents, Loc.T("Procesy, které se v úseku spustily nebo skončily"));
        ToolTipService.SetToolTip(historyPageGoTo, Loc.T("Ukáže vybraný proces v Procesech, dokud ještě běží"));
        titleRow.Children.Add(titleSide); Grid.SetColumn(commands, 1); titleRow.Children.Add(commands);
        Grid.SetRow(titleRow, 3); historyPageContent.Children.Add(titleRow);

        var header = historyPageHeaderRow;
        foreach (var width in HistoryPageColumns) header.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        header.ColumnDefinitions[0].MinWidth = 140;
        for (int i = 0; i < HistoryPageColumns.Length; ++i) {
            int column = i;
            var button = Button(""); button.BorderThickness = new Thickness(0); button.Height = 26; button.Padding = new Thickness(i == 0 ? 12 : 0, 0, i == 0 ? 0 : 10, 0); button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.FontSize = 11; button.CornerRadius = new CornerRadius(0); button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            button.Click += (_, _) => SortHistoryProcesses(column);
            AutomationProperties.SetAutomationId(button, "history-sort-" + i);
            Grid.SetColumn(button, i); header.Children.Add(button); historyPageHeaders.Add(button);
        }
        // The PID stands at the right end of the name column, as a quiet number under this word.
        var pidLabel = Label("PID", 11, 0x95a4ad); pidLabel.HorizontalAlignment = HorizontalAlignment.Right; pidLabel.VerticalAlignment = VerticalAlignment.Center; pidLabel.Margin = new Thickness(0, 0, 8, 0); pidLabel.IsHitTestVisible = false;
        header.Children.Add(pidLabel);
        UpdateHistoryHeaders();
        Grid.SetRow(header, 4); historyPageContent.Children.Add(header);

        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 28d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); historyPageList.ItemContainerStyle = style;
        historyPageList.ItemTemplate = (DataTemplate)historyPageTemplates["HistoryProcess"]; historyPageList.ItemsSource = historyPageRows;
        AutomationProperties.SetName(historyPageList, Loc.T("Procesy vybraného okamžiku nebo úseku")); AutomationProperties.SetAutomationId(historyPageList, "history-processes");
        Grid.SetRow(historyPageList, 5); historyPageContent.Children.Add(historyPageList);
        historyPageSource.TextWrapping = TextWrapping.NoWrap; AutomationProperties.SetAutomationId(historyPageSource, "history-source");
        Grid.SetRow(historyPageSource, 6); historyPageContent.Children.Add(historyPageSource);

        // The starts and ends of processes take the place of the table of processes while the third choice of the switch is on.
        foreach (var width in new[] { new GridLength(70), new GridLength(80), new GridLength(1, GridUnitType.Star), new GridLength(60), new GridLength(170), new GridLength(90), new GridLength(80) })
            historyPageEventHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        historyPageEventHeader.ColumnDefinitions[2].MinWidth = 120;
        string[] eventNames = [Loc.T("Čas"), Loc.T("Událost"), Loc.T("Proces"), "PID", Loc.T("Rodič"), Loc.T("Doba"), Loc.T("Kód")];
        for (int i = 0; i < eventNames.Length; ++i) {
            var label = Label(eventNames[i], 11, 0x95a4ad); label.VerticalAlignment = VerticalAlignment.Center; label.Margin = new Thickness(i == 0 ? 12 : 0, 0, 0, 0);
            Grid.SetColumn(label, i); historyPageEventHeader.Children.Add(label);
        }
        Grid.SetRow(historyPageEventHeader, 4); historyPageContent.Children.Add(historyPageEventHeader);
        historyPageEventList.ItemContainerStyle = style;
        historyPageEventList.ItemTemplate = (DataTemplate)historyPageTemplates["HistoryEvent"];
        AutomationProperties.SetName(historyPageEventList, Loc.T("Procesy spuštěné a ukončené ve vybraném úseku")); AutomationProperties.SetAutomationId(historyPageEventList, "history-events-list");
        Grid.SetRow(historyPageEventList, 5); historyPageContent.Children.Add(historyPageEventList);

        historyPageNotice.Children.Add(historyPageNoticeText); historyPageNotice.Children.Add(historyPageSettingsLink);
        historyPageNoticeText.TextWrapping = TextWrapping.Wrap; historyPageNoticeText.TextAlignment = TextAlignment.Center; historyPageNoticeText.MaxWidth = 560;
        AutomationProperties.SetAutomationId(historyPageNoticeText, "history-notice"); AutomationProperties.SetAutomationId(historyPageSettingsLink, "history-settings-link");
        historyPageSettingsLink.Click += (_, _) => OpenHistorySettings();
        historyPageResources.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); historyPageResources.RowDefinitions.Add(new RowDefinition());
        historyPageHint.Children.Add(historyPageHintText); historyPageHint.Children.Add(historyPageHintLink);
        AutomationProperties.SetAutomationId(historyPageHintText, "history-hint"); AutomationProperties.SetAutomationId(historyPageHintLink, "history-hint-link");
        historyPageHintLink.Click += (_, _) => OpenHistorySettings();
        historyPageResources.Children.Add(historyPageHint);
        Grid.SetRow(historyPageContent, 1); Grid.SetRow(historyPageNotice, 1);
        historyPageResources.Children.Add(historyPageContent); historyPageResources.Children.Add(historyPageNotice);

        WireHistoryResources();
        // The graph and the table share what the rest of the page leaves; the graph goes down to a low strip of its own.
        historyPageResources.SizeChanged += (_, args) => historyPageGraph.Height = Math.Clamp((args.NewSize.Height - 232 - (historyPageHint.Visibility == Visibility.Visible ? 24 : 0)) / 2, 56, 320);
        return historyPageResources;
    }

    private void WireHistoryResources()
    {
        historyPageMetric.SelectionChanged += (_, _) => {
            if (historyPageBuilding || historyPageMetric.SelectedIndex < 0 || historyPageMetric.SelectedIndex >= historyPageChoices.Length) return;
            var next = historyPageChoices[historyPageMetric.SelectedIndex];
            if (next == historyPageChoice) return;
            historyPageChoice = next; historyPagePicture = null; historyPageHover = null;
            RefreshHistoryResources();
        };
        historyPagePeriod.SelectionChanged += (_, _) => {
            if (historyPageBuilding || historyPagePeriod.SelectedIndex < 0 || historyPagePeriod.SelectedIndex >= historyPagePeriods.Length || historyPageWindow is not { } window) return;
            int seconds = historyPagePeriods[historyPagePeriod.SelectedIndex];
            if (seconds == historyPagePeriodWanted && seconds * 1000L == window.PeriodMs) return;
            historyPagePeriodWanted = seconds; window.SetPeriod(seconds * 1000L);
            RefreshHistoryResources();
        };
        historyPageNow.Click += (_, _) => { historyPageWindow?.GoNow(); RefreshHistoryResources(); };
        historyPageClear.Click += (_, _) => { historyPageWindow?.ClearPick(); RefreshHistoryResources(); };
        historyPageEvents.Click += (_, _) => { historyPageWindow?.ChooseMode(HistoryScopeMode.Events); RefreshHistoryResources(); };
        historyPageMoment.Click += (_, _) => { historyPageWindow?.ChooseMode(HistoryScopeMode.Moment); RefreshHistoryResources(); };
        historyPageStretch.Click += (_, _) => { historyPageWindow?.ChooseMode(HistoryScopeMode.Stretch); RefreshHistoryResources(); };
        historyPageGoTo.Click += (_, _) => GoToHistoryProcess();
        historyPageList.SelectionChanged += (_, _) => UpdateHistoryGoTo();
        historyPageList.DoubleTapped += (_, _) => GoToHistoryProcess();
        historyPageList.KeyDown += (_, args) => { if (args.Key == VirtualKey.Enter) { GoToHistoryProcess(); args.Handled = true; } };
        // Ctrl+C copies the row of a list of Historie as tab-separated cells, as the lists of the other pages do.
        foreach (var list in new ListView[] { historyPageList, historyPageEventList, appHistoryList }) list.KeyDown += (_, args) => {
            if (args.Key != VirtualKey.C || !ShortcutModifier(VirtualKey.Control) || ShortcutModifier(VirtualKey.Menu) || HistoryRowText(list.SelectedItem) is not { } row) return;
            CopyText(row); args.Handled = true;
        };

        var graph = historyPageGraph;
        graph.Hovered += time => { historyPageHover = time; UpdateHistoryReadout(); };
        graph.Pinned += time => { historyPageWindow?.Pin(time); RefreshHistoryResources(); };
        graph.Dragged += (anchor, cursor, final) => {
            if (historyPageWindow is not { } window) return;
            window.Select(anchor, cursor); historyPageDragging = !final;
            historyPageHover = cursor; RefreshHistoryResources();
        };
        graph.ZoomRequested += (time, factor) => { historyPageWindow?.ZoomAround(time, factor); RefreshHistoryResources(); };
        graph.Stepped += (direction, extend) => {
            if (historyPageWindow is not { } window) return;
            long step = Math.Max(HistoryWindow.MinimumStretchMs, window.LengthMs / 100);
            if (extend) window.ExtendTo((window.Pick?.CursorMs ?? window.EndMs) + direction * step); else window.MoveMoment(direction * step);
            historyPageHover = window.Pick?.CursorMs; RefreshHistoryResources();
        };
        // The window is the selection then, so the selection itself goes and leaves the graph clear.
        graph.ZoomSelectionRequested += () => {
            if (historyPageWindow is { Pick: { Point: false } stretch } window) { window.ZoomTo(stretch.StartMs, stretch.EndMs); window.ClearPick(); RefreshHistoryResources(); }
        };
        graph.ClearSelectionRequested += () => { historyPageWindow?.ClearPick(); RefreshHistoryResources(); };
        graph.EscapePressed += () => { if (historyPageWindow?.Escape() == true) RefreshHistoryResources(); };
        historyPageResources.KeyDown += (_, args) => {
            if (args.Key != VirtualKey.Escape || args.Handled || historyPageMetric.IsDropDownOpen || historyPagePeriod.IsDropDownOpen) return;
            if (historyPageWindow?.Escape() == true) { RefreshHistoryResources(); args.Handled = true; }
        };

        var strip = historyPageStrip;
        strip.Moved += delta => { historyPageWindow?.MoveBy(delta); RefreshHistoryResources(); };
        strip.StartChanged += time => { historyPageWindow?.SetStart(time); RefreshHistoryResources(); };
        strip.EndChanged += time => { historyPageWindow?.SetEnd(time); RefreshHistoryResources(); };
        strip.Centered += time => { if (historyPageWindow is { } window) { window.MoveBy(time - (window.StartMs + window.EndMs) / 2); RefreshHistoryResources(); } };
        Closed += (_, _) => historyPageReader.Stop();
    }

    /// <summary>Shows the page chosen by the two buttons at the top of Historie.</summary>
    private void ApplyHistoryPage()
    {
        bool resources = historyPageShowsResources;
        if (view == DesktopView.AppHistory) { search.Visibility = resources ? Visibility.Visible : Visibility.Collapsed; if (resources) SetNavigationSearchText(historyQuery); }
        historyPageResources.Visibility = resources ? Visibility.Visible : Visibility.Collapsed;
        appHistoryCard.Visibility = appHistoryInfo.Visibility = appHistoryCommands.Visibility = resources ? Visibility.Collapsed : Visibility.Visible;
        foreach (var (button, selected) in new[] { (historyPageResourcesButton, resources), (historyPageAppsButton, !resources) }) {
            button.Background = selected ? choiceSelected : choiceIdle; button.Foreground = selected ? performanceInk : performanceMuted;
        }
        if (resources) ActivateHistoryResources(); else { StopHistoryResources(); ReloadAppHistory(); }
    }

    private void ChooseHistoryPage(bool resources)
    {
        if (historyPageShowsResources == resources) return;
        historyPageShowsResources = resources;
        ApplyHistoryPage();
    }

    private HistorySeriesKey? historyPageWanted;
    private string historyQuery = "";

    /// <summary>Filters the processes of the page, those of a moment or stretch and those that started or ended in it, by name or PID.</summary>
    private void SetHistoryQuery(string text)
    {
        if (historyQuery == text) return;
        historyQuery = text; historyPageLinesDirty = true; historyPageEventsFor = null;
        RefreshHistoryResources();
    }


    /// <summary>Makes the page open on the quantity of the graph a time was taken from, ranked by the same quantity, once the list holds it.</summary>
    private void WantHistoryGraph(ResourceRow resource)
    {
        historyPageWanted = model.StoredKey(resource.History);
        historyPageSortColumn = GraphUx.ColumnFor(resource.Kind); historyPageSortDescending = true; historyPageLinesDirty = true;
        UpdateHistoryHeaders();
        ApplyWantedHistoryChoice();
    }

    private void ApplyWantedHistoryChoice()
    {
        if (historyPageWanted is not { } key || historyPageChoices.Length == 0) return;
        historyPageWanted = null;
        int index = GraphUx.ChoiceIndex(historyPageChoices, key);
        if (index < 0 || historyPageChoices[index] == historyPageChoice) return;
        historyPageChoice = historyPageChoices[index]; historyPagePicture = null; historyPageHover = null;
        historyPageBuilding = true; historyPageMetric.SelectedIndex = index; historyPageBuilding = false;
    }

    private void ActivateHistoryResources()
    {
        long now = HistoryNow();
        historyPageActive = true; historyPageClockMs = 0; historyPageSeriesAtMs = 0; historyPageInfoAtMs = 0;
        historyPageWindow ??= new HistoryWindow(now, HistoryWindow.DefaultPeriodSeconds * 1000L);
        RefreshHistoryResources();
    }

    private void StopHistoryResources()
    {
        historyPageActive = false; historyPageReader.Stop();
    }

    /// <summary>Opens the page at a moment or a stretch, in milliseconds since 1970: the command of the Performance graphs.</summary>
    private void ShowHistoryResources(long fromMs, long toMs)
    {
        long now = HistoryNow();
        historyPageWindow ??= new HistoryWindow(now, HistoryWindow.DefaultPeriodSeconds * 1000L);
        historyPageWindow.Tick(now);
        historyPageWindow.Reveal(fromMs, toMs, HistoryWindow.Periods(historyDisk?.State.Info.FirstMs ?? 0, now));
        historyPagePeriodWanted = (int)(historyPageWindow.PeriodMs / 1000);
        historyPageShowsResources = true;
        if (view == DesktopView.AppHistory) ApplyHistoryPage(); else ShowView(DesktopView.AppHistory);
        historyPageGraph.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Runs on every tick of the window: takes in what the history worker has read and draws again when the clock moved on a
    /// second or something came in. Nothing runs while the page is not shown or the window is minimized.
    /// </summary>
    private void PumpHistoryResources()
    {
        if (!historyPageActive || !historyPageShowsResources || view != DesktopView.AppHistory || settingsOpen || WindowResting) return;
        RefreshHistoryResources();
    }

    private void SetHistoryChoices(HistoryChoice[] next)
    {
        if (next.SequenceEqual(historyPageChoices)) return;
        historyPageChoices = next;
        historyPageBuilding = true;
        historyPageMetric.Items.Clear();
        foreach (var choice in next) historyPageMetric.Items.Add(choice.Title);
        int index = Array.FindIndex(next, choice => historyPageChoice is { } current && choice.Key == current.Key);
        if (index < 0 && next.Length > 0) index = 0;
        historyPageMetric.SelectedIndex = index;
        var chosen = index >= 0 ? next[index] : null;
        if (chosen?.Key != historyPageChoice?.Key) historyPagePicture = null;
        historyPageChoice = chosen;
        historyPageBuilding = false;
    }

    private void SetHistoryPeriods(int[] periods, int effective)
    {
        if (!periods.SequenceEqual(historyPagePeriods) || historyPagePeriod.Items.Count != periods.Length) {
            historyPagePeriods = periods;
            historyPageBuilding = true;
            historyPagePeriod.Items.Clear();
            foreach (int seconds in periods) historyPagePeriod.Items.Add(HistoryPeriodName(seconds));
            historyPageBuilding = false;
        }
        int index = Array.IndexOf(periods, effective);
        if (historyPagePeriod.SelectedIndex != index) { historyPageBuilding = true; historyPagePeriod.SelectedIndex = index; historyPageBuilding = false; }
    }

    internal static string HistoryPeriodName(int seconds) => seconds switch {
        3600 => Loc.T("1 hodina"), 10_800 => Loc.T("3 hodiny"), 86_400 => Loc.T("24 hodin"), 259_200 => Loc.T("3 dny"), 604_800 => Loc.T("7 dní"), _ => Loc.T("30 dní")
    };

    /// <summary>
    /// Draws the page again: the graph, the strip and the processes for the window as it stands. Asks the worker for what they
    /// lack and keeps what is on screen until it is in. The history on disk is joined with what memory holds of the newest
    /// minutes, and memory alone is drawn when the store cannot be read; the sentence about recording stands above the page then,
    /// and replaces it only when memory has nothing either.
    /// </summary>
    private void RefreshHistoryResources()
    {
        if (!historyPageActive) return;
        long now = HistoryNow();
        var disk = historyDisk;
        var state = disk?.State ?? HistoryDiskState.Absent;
        bool memoryHas = model.AllResources.Any(device => device.History.Count > 0);
        string? sentence = HistoryResourcesNotice.Of(state);
        if (sentence is not null && !memoryHas) {
            if (historyPageNoticeText.Text != sentence) historyPageNoticeText.Text = sentence;
            historyPageNotice.Visibility = Visibility.Visible; historyPageContent.Visibility = Visibility.Collapsed; historyPageHint.Visibility = Visibility.Collapsed;
            historyPageSettingsLink.Visibility = state.Stage == HistoryDiskStage.Absent ? Visibility.Collapsed : Visibility.Visible;
            historyPageReader.Stop();
            // A store that is still being opened, or whose state is old, is asked again so that the page notices when something is recorded.
            if (disk is not null && Math.Abs(now - historyPageInfoAtMs) >= 2000) { historyPageInfoAtMs = now; disk.Refresh(); }
            return;
        }
        historyPageNotice.Visibility = Visibility.Collapsed; historyPageContent.Visibility = Visibility.Visible;
        if (sentence is not null) {
            if (historyPageHintText.Text != sentence) historyPageHintText.Text = sentence;
            historyPageHintLink.Visibility = state.Stage == HistoryDiskStage.Absent ? Visibility.Collapsed : Visibility.Visible;
        }
        SetVisible(historyPageHint, sentence is not null);
        bool diskUsable = disk is not null && state.Readable;
        historyPageClock.Observe(NativeMonitor.MonotonicNowNs, now);
        long offsetNs = historyPageClock.OffsetNs;
        var window = historyPageWindow ??= new HistoryWindow(now, HistoryWindow.DefaultPeriodSeconds * 1000L);
        if (Math.Abs(now - historyPageInfoAtMs) >= HistoryInfoEveryMs) { historyPageInfoAtMs = now; disk?.Refresh(); }
        // The periods reach as far back as the oldest thing that is held, on disk or in memory.
        long firstMs = diskUsable && state.Info.Days > 0 && state.Info.FirstMs > 0 ? state.Info.FirstMs : 0;
        foreach (var device in model.AllResources)
            if (device.History.Count > 0 && HistoryMemory.WallMs(device.History.FirstTime, offsetNs) is var held && (firstMs == 0 || held < firstMs)) firstMs = held;
        var periods = HistoryWindow.Periods(firstMs, now);
        int effective = HistoryWindow.Resolve(historyPagePeriodWanted, periods);
        SetHistoryPeriods(periods, effective);
        if (effective * 1000L != window.PeriodMs) window.SetPeriod(effective * 1000L);
        if (Math.Abs(now - historyPageClockMs) >= HistoryClockEveryMs) { historyPageClockMs = now; window.Tick(now); }
        window.SnapMs = historyPageStrip.MsPerPixel * 3;
        PollHistoryChoices(disk, window, now, diskUsable);
        ApplyWantedHistoryChoice();

        var choice = historyPageChoice;
        var strip = historyPageStrip;
        double graphWidth = historyPageGraph.PlotWidth, stripWidth = strip.PlotWidth;
        long periodStart = window.PeriodStartMs;
        if (choice is not null) {
            historyPageCurve.Want(choice.Key, HistoryGrid.For((int)Math.Max(1, (window.LengthMs + 999) / 1000), graphWidth, window.EndMs));
            historyPageStripCurve.Want(choice.Key, HistoryGrid.For((int)(window.PeriodMs / 1000), stripWidth, now));
        } else { historyPageCurve.Want(null, default); historyPageStripCurve.Want(null, default); }
        historyPageCurve.Pump(disk, now); historyPageStripCurve.Pump(disk, now);
        var liveSeries = choice is null ? null : model.LiveSeries(choice.Key);
        FillHistoryLive(liveSeries, offsetNs);
        bool memoryOnly = !diskUsable || historyPageCurve.Failed;
        var live = liveSeries is null ? null : historyPageLive;
        var picture = historyPageCurve.Picture(window.StartMs, window.EndMs, now, live, memoryOnly);
        var stripPicture = historyPageStripCurve.Picture(periodStart, now, now, live, memoryOnly || historyPageStripCurve.Failed);
        historyPagePicture = picture;

        uint color = choice?.Color ?? 0x80c5c0;
        var unit = choice?.Unit ?? ChartUnit.Percent;
        historyPageScale = ScaleOf(choice, picture);
        historyPageGraph.Show(picture, unit, historyPageScale, color, window.Pick, now);
        historyPageGraph.Notice(picture is not null ? "" : choice is null || memoryOnly ? Loc.T("V tomto období není zaznamenáno nic k zobrazení") : historyPageCurve.Failed ? Loc.T("Historii z disku se nepodařilo přečíst.") : Loc.T("Čtu historii z disku…"));
        strip.Show(stripPicture, ScaleOf(choice, stripPicture), color, periodStart, now, window.StartMs, window.EndMs, now);
        historyPageSwatch.Background = Display.Brush(color);
        SetVisible(historyPageNow, !window.Following);
        UpdateHistoryReadout();
        RefreshHistoryProcesses(disk, window, now, offsetNs, diskUsable);
    }

    /// <summary>Copies the samples memory holds of the drawn quantity, again only when they changed.</summary>
    private void FillHistoryLive(HistorySeries? series, long offsetNs)
    {
        var live = historyPageLive;
        if (series is null) { live.Count = 0; historyPageLiveFrom = null; return; }
        if (ReferenceEquals(historyPageLiveFrom, series) && live.Revision == series.Revision && live.OffsetNs == offsetNs) return;
        live.Ensure(series.Count);
        live.Count = series.CopyTo(live.Times, live.Values, live.Breaks);
        live.Revision = series.Revision; live.OffsetNs = offsetNs; historyPageLiveFrom = series;
    }

    /// <summary>F5 on the page: reads again everything it shows, and keeps the picture until the new one is in.</summary>
    private void RefreshHistoryPage()
    {
        historyPageCurve.Invalidate(); historyPageStripCurve.Invalidate(); historyPageReader.Reset();
        historyPageMemory = null; historyPageMemoryAnswer = null; historyPageShown = null; historyPageLinesDirty = true; historyPageEventsFor = null;
        historyPageSeriesAtMs = 0; historyPageInfoAtMs = 0;
        historyDisk?.Refresh();
        RefreshHistoryResources();
    }

    private static double ScaleOf(HistoryChoice? choice, HistoryPicture? picture)
    {
        if (choice is null) return 100;
        double observed = picture?.Points.Maximum() ?? 0;
        // A processor at five percent all day would be a flat line on a scale of a hundred; the axis names the scale in use.
        if (choice.Unit == ChartUnit.Percent) return ChartView.ScaleMaximum(Math.Max(observed * 1.05, 10), choice.Capacity > 0 ? choice.Capacity : double.MaxValue);
        return choice.Capacity > 0 && choice.Unit == ChartUnit.Bytes ? choice.Capacity : ChartView.ScaleMaximum(Math.Max(observed, 1), double.MaxValue);
    }

    /// <summary>
    /// Makes the list of quantities from what the store recorded in the period and from the series memory holds, so that it is
    /// complete without the store too. The store is asked again every two minutes.
    /// </summary>
    private void PollHistoryChoices(HistoryDisk? disk, HistoryWindow window, long now, bool diskUsable)
    {
        bool changed = false;
        if (historyPageSeriesRead is { IsCompleted: true } done) {
            historyPageSeriesRead = null;
            if (done.IsCompletedSuccessfully) { historyPageDiskSeries = done.Result; changed = true; } else _ = done.Exception;
        }
        if (historyPageSeriesRead is null && diskUsable && Math.Abs(now - historyPageSeriesAtMs) >= (historyPageChoices.Length > 0 ? HistoryChoicesEveryMs : 2000)) {
            historyPageSeriesAtMs = now;
            long from = window.PeriodStartMs, to = now + 1;
            historyPageSeriesRead = disk!.Run(store => store.QuerySeries(from, to));
        }
        if (!diskUsable && (historyPageChoices.Length == 0 || Math.Abs(now - historyPageSeriesAtMs) >= HistoryChoicesEveryMs)) { historyPageSeriesAtMs = now; changed = true; }
        // The devices get their names a moment after the start, and an adapter can come or go: the list follows their titles.
        var names = new HashCode();
        foreach (var device in model.AllResources) { names.Add(device.Id); names.Add(device.Title); names.Add(device.Description); }
        int titles = names.ToHashCode();
        if (titles != historyPageTitles) { historyPageTitles = titles; changed = true; }
        if (!changed && historyPageChoices.Length > 0) return;
        var all = new List<NksTaskMgr.Native.HistorySeries>(historyPageDiskSeries);
        foreach (var key in model.LiveKeys) all.Add(new(key, ""));
        // Several adapters or disks differ only in their number, so their description goes with the title, as on the tiles.
        SetHistoryChoices(HistoryChoices.Build(all, id => model.AllResources.FirstOrDefault(device => device.Id == id) is { } found
            ? (found.Kind is ResourceKind.Network or ResourceKind.Disk ? DeviceCaption(found) : found.Title, found.Kind, found.Kind == ResourceKind.Memory ? found.Capacity : 0) : null));
    }

    /// <summary>The line under the head: the value under the pointer or the newest one, or why there is none, with its time.</summary>
    private void UpdateHistoryReadout()
    {
        var choice = historyPageChoice;
        string text = HistoryReadout.Describe(historyPagePicture, historyPageHover, HistoryNow(), choice?.Unit ?? ChartUnit.Percent);
        if (historyPageWindow?.Pick is { Point: false } stretch && HistoryReadout.Stretch(historyPagePicture, stretch.StartMs, stretch.EndMs, choice?.Unit ?? ChartUnit.Percent) is { Length: > 0 } summary)
            text += "      " + summary;
        if (historyPageReadout.Text != text) { historyPageReadout.Text = text; AutomationProperties.SetHelpText(historyPageGraph, text); }
        historyPageGraph.SetCursor(historyPageHover);
    }

    /// <summary>What memory holds of a scope; asked again for another scope, and every few seconds for one that follows the clock.</summary>
    private ProcessHistorySelection MemorySelection(HistoryScope scope, long now, long offsetNs, bool following)
    {
        if (historyPageMemory is { } cached && HistoryProcessReader.Near(cached.Scope, scope, following) && cached.Scope.Mode == scope.Mode && Math.Abs(now - cached.TimeMs) < 5000) return cached.Selection;
        var selection = model.SelectProcessHistory(HistoryMemory.MonotonicNs(scope.StartMs, offsetNs), HistoryMemory.MonotonicNs(scope.EndMs, offsetNs));
        historyPageMemory = (scope, now, selection);
        return selection;
    }

    /// <summary>A row of any list of Historie as tab-separated cells, for the clipboard.</summary>
    private static string? HistoryRowText(object? item) => item switch {
        HistoryProcessLine line => string.Join('\t', line.NameText, line.PidText, line.CpuText, line.MemoryText, line.DiskText, line.NetworkText),
        ProcessEventRow row => row.Line,
        AppHistoryRow row => string.Join('\t', row.Name, row.Detail, row.CpuText, row.NetworkText, row.MeteredText),
        _ => null
    };

    private void RefreshHistoryProcesses(HistoryDisk? disk, HistoryWindow window, long now, long offsetNs, bool diskUsable)
    {
        var scope = window.Scope;
        bool events = scope.Mode == HistoryScopeMode.Events;
        SetVisible(historyPageList, !events); SetVisible(historyPageHeaderRow, !events);
        SetVisible(historyPageEventList, events); SetVisible(historyPageEventHeader, events);
        HistoryProcessAnswer? answer = null;
        string source;
        if (events) {
            historyPageReader.Stop();
            source = ShowHistoryEvents(scope, window.Following);
        } else {
            answer = HistoryProcessesFor(disk, window, scope, now, offsetNs, diskUsable);
            if (!ReferenceEquals(answer, historyPageShown) || historyPageLinesDirty) {
                historyPageShown = answer; historyPageLinesDirty = false;
                ulong physical = model.AllResources.FirstOrDefault(row => row.Kind == ResourceKind.Memory) is { Capacity: > 0 } memory ? (ulong)memory.Capacity : 0;
                bool heat = processTable.Columns.HeatMap;
                var made = answer is null ? [] : answer.Rows is { } rows ? HistoryProcessLines.Build(rows, answer.Scope.Moment, physical, heat)
                    : answer.Result is { } result ? HistoryProcessLines.Build(result, answer.Scope.Moment, physical, heat) : [];
                LendHistoryIcons(made);
                var built = GraphUx.FilterLines(HistoryProcessLines.Sort(made, historyPageSortColumn, historyPageSortDescending), historyQuery);
                if (!SameHistoryLines(built, historyPageLines)) {
                    var selected = (historyPageList.SelectedItem as HistoryProcessLine)?.Key;
                    historyPageLines = built;
                    ShowHistoryLines(built);
                    if (selected is { } key && historyPageRows.FirstOrDefault(line => line.Key == key) is { } same) historyPageList.SelectedItem = same;
                }
            }
            source = HistoryProcessLines.Source(answer, historyPageReader.Reading);
            if (historyQuery.Trim().Length > 0 && historyPageLines.Length == 0 && answer is not null) source = Loc.F("Hledání „{0}“ nic nenašlo.", historyQuery.Trim());
        }
        string title = events ? HistoryProcessLines.EventsTitle(scope, now) : HistoryProcessLines.Title(answer?.Scope ?? scope, now);
        if (historyPageTitle.Text != title) historyPageTitle.Text = title;
        if (historyPageSource.Text != source) historyPageSource.Text = source;
        SetVisible(historyPageClear, window.Pick is not null);
        foreach (var (button, selected) in new[] { (historyPageMoment, scope.Mode == HistoryScopeMode.Moment), (historyPageStretch, scope.Mode == HistoryScopeMode.Stretch), (historyPageEvents, events) }) {
            button.Background = selected ? choiceSelected : choiceIdle; button.Foreground = selected ? performanceInk : performanceMuted;
        }
        UpdateHistoryGoTo();
    }

    /// <summary>
    /// The processes of a scope, from memory while it holds the start of it or when the store cannot be read, otherwise from the
    /// store; and from memory when the store has nothing for it but memory has something.
    /// </summary>
    private HistoryProcessAnswer? HistoryProcessesFor(HistoryDisk? disk, HistoryWindow window, HistoryScope scope, long now, long offsetNs, bool diskUsable)
    {
        int rank = HistoryProcessLines.RankFor(historyPageSortColumn);
        var selection = MemorySelection(scope, now, offsetNs, window.Following);
        long memoryFirstMs = selection.RetainedFrames > 0 ? HistoryMemory.WallMs(selection.FirstRetainedNs, offsetNs) : 0;
        if (HistoryMemory.Source(scope, selection.RetainedFrames, memoryFirstMs, diskUsable) == HistoryMomentSource.Memory) {
            historyPageReader.Stop();
            return MemoryAnswer(scope, selection, rank, false);
        }
        if (!historyPageDragging) historyPageReader.Want(scope, Math.Max(60_000, historyPageCurve.Grid.StepMs), rank, window.Following);
        historyPageReader.Pump(disk, now);
        var answer = historyPageReader.Answer;
        if (answer is not null && !historyPageReader.Reading && (answer.Failed || answer.Result is null)
            && HistoryMoment.Shown(false, selection.FrameCount) == HistoryMomentSource.Memory)
            return MemoryAnswer(scope, selection, rank, !answer.Failed);
        return answer;
    }

    private HistoryProcessAnswer MemoryAnswer(HistoryScope scope, ProcessHistorySelection selection, int rank, bool fallback)
    {
        if (historyPageMemoryAnswer is { } kept && ReferenceEquals(kept.Selection, selection) && kept.Fallback == fallback && kept.Answer.Scope == scope) return kept.Answer;
        var answer = HistoryMemory.Answer(scope, selection, rank, fallback);
        historyPageMemoryAnswer = (answer, selection, fallback);
        return answer;
    }

    /// <summary>
    /// Lists the processes that started and ended in the scope, from the timeline of the application, and returns the line under
    /// the list: from when the timeline is available when the scope reaches before that, or that nothing happened in it.
    /// </summary>
    private string ShowHistoryEvents(HistoryScope scope, bool following)
    {
        int version = processTimeline.Version;
        if (historyPageEventsFor is not { } shown || shown.Version != version || !HistoryProcessReader.Near(shown.Scope, scope, following)) {
            var rows = GraphUx.FilterEvents(HistoryEvents.Rows(processTimeline.Entries, scope.StartMs, scope.EndMs, historyPageEventCache), historyQuery);
            historyPageEventList.ItemsSource = rows;
            historyPageEventsFor = (scope, version, rows.Count);
        }
        int count = historyPageEventsFor!.Value.Count;
        var coverage = HistoryEvents.Coverage(scope.StartMs, scope.EndMs, processTimeline.ObservingSince);
        return coverage != HistoryEventCoverage.Inside ? HistoryEvents.Sentence(processTimeline.ObservingSince)
            : count == 0 ? historyQuery.Trim().Length > 0 ? Loc.F("Hledání „{0}“ nic nenašlo.", historyQuery.Trim()) : Loc.T("V úseku se nespustil ani neukončil žádný proces.") : "";
    }

    /// <summary>Puts the new lines into the list row by row, so that a refresh keeps the place it was scrolled to.</summary>
    private void ShowHistoryLines(HistoryProcessLine[] lines)
    {
        bool focused = FocusManager.GetFocusedElement(historyPageList.XamlRoot) is DependencyObject element && ContextAncestor<ListView>(element, historyPageResources) == historyPageList;
        for (int i = 0; i < lines.Length; ++i)
            if (i == historyPageRows.Count) historyPageRows.Add(lines[i]);
            else if (!SameHistoryLine(historyPageRows[i], lines[i])) historyPageRows[i] = lines[i];
        while (historyPageRows.Count > lines.Length) historyPageRows.RemoveAt(historyPageRows.Count - 1);
        // Replacing the focused row would leave the keyboard nowhere.
        if (focused && FocusManager.GetFocusedElement(historyPageList.XamlRoot) is null) historyPageList.Focus(FocusState.Programmatic);
    }

    /// <summary>An ended process has no file to ask for its icon any more, so it takes the one of a running process of its name.</summary>
    private void LendHistoryIcons(HistoryProcessLine[] lines)
    {
        if (lines.Length == 0) return;
        var running = new HashSet<ProcessKey>(); var named = new Dictionary<string, ProcessKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in model.Processes) { if (row.Ended) continue; running.Add(row.Key); named.TryAdd(row.Name, row.Key); }
        foreach (var line in lines) if (!running.Contains(line.Key) && named.TryGetValue(line.NameText, out var other)) line.Stand = other;
    }

    private static bool SameHistoryLine(HistoryProcessLine a, HistoryProcessLine b) =>
        a.Key == b.Key && a.CpuText == b.CpuText && a.MemoryText == b.MemoryText && a.DiskText == b.DiskText && a.NetworkText == b.NetworkText;

    private static bool SameHistoryLines(HistoryProcessLine[] a, HistoryProcessLine[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i) if (!SameHistoryLine(a[i], b[i])) return false;
        return true;
    }

    private ProcessRow? RunningHistoryProcess() =>
        historyPageList.SelectedItem is HistoryProcessLine line ? model.Processes.FirstOrDefault(row => row.Key == line.Key) : null;

    private void UpdateHistoryGoTo()
    {
        bool running = RunningHistoryProcess() is not null;
        if (historyPageGoTo.IsEnabled != running) historyPageGoTo.IsEnabled = running;
    }

    /// <summary>Shows the selected process in Procesy when it still runs.</summary>
    private void GoToHistoryProcess()
    {
        if (RunningHistoryProcess() is { } row) RevealProcess(row);
    }

    private void SortHistoryProcesses(int column)
    {
        historyPageSortDescending = historyPageSortColumn == column ? !historyPageSortDescending : column != HistoryProcessLines.ColumnName;
        historyPageSortColumn = column; historyPageLinesDirty = true;
        UpdateHistoryHeaders(); RefreshHistoryResources();
    }

    private void UpdateHistoryHeaders()
    {
        string[] names = [Loc.T("Proces"), "CPU", Loc.T("Paměť"), Loc.T("Disk"), Loc.T("Síť")];
        for (int i = 0; i < historyPageHeaders.Count; ++i) {
            string arrow = i == historyPageSortColumn ? historyPageSortDescending ? " ↓" : " ↑" : "";
            historyPageHeaders[i].Content = names[i] + arrow;
            AutomationProperties.SetName(historyPageHeaders[i], Loc.F("Řadit podle: {0}", names[i]) + (arrow.Length > 0 ? historyPageSortDescending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : ""));
        }
    }

    /// <summary>Opens Nastavení at the history section, where recording is switched on.</summary>
    private void OpenHistorySettings()
    {
        ShowSettings();
        DispatcherQueue.TryEnqueue(() => {
            if (!settingsOpen || settingRows.Find(row => row.Row.Key == HistorySettings.EnabledKey) is not { } first) return;
            settingsScroll.UpdateLayout();
            first.Line.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    /// <summary>Forgets what was read, after the stored history was deleted.</summary>
    private void ResetHistoryResources()
    {
        historyPageCurve.Reset(); historyPageStripCurve.Reset(); historyPageReader.Reset();
        historyPageShown = null; historyPageLinesDirty = true; historyPageSeriesAtMs = 0;
    }
}
