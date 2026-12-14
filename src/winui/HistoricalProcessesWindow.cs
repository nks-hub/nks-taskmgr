using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;
using WinRT;

namespace NksTaskMgr.WinUI;

/// <summary>Captured process samples at the selected chart time: one short header, the metric switch and the table;
/// retention, precision and identity details stay available in tooltips and the selected-row line.</summary>
internal sealed class HistoricalProcessesWindow : Window
{
    private readonly Grid root = new() { Padding = new Thickness(16, 12, 16, 12), RowSpacing = 8, Background = Display.Brush(0x171d21) };
    private readonly TextBlock when = Text("", 14, 0xe9eef0), system = Text("", 12, 0x95a4ad), count = Text("", 12, 0x95a4ad), gaps = Text("", 12, 0xe0b04a), selected = Text("", 12, 0x95a4ad);
    // Which of the two histories the window shows: memory, or the history on disk.
    private readonly TextBlock origin = Text("", 12, 0x95a4ad);
    private StoredView? stored;
    private bool closed;
    private readonly Border info = new() { Child = Text("ⓘ", 15, 0x95a4ad), Padding = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ListView list = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
    private readonly ProcessHistoryRows rows = new();
    private readonly ProcessHistoryTemplates templates = new();
    private readonly Dictionary<ProcessHistoryMetric, Button> metricButtons = [];
    private ProcessHistorySelection selection;
    private ProcessHistoryMetric metric;
    private readonly TextBlock[] headingLabels = new TextBlock[7];
    private readonly ProcessTimeline? timeline;
    private readonly Expander lifecycle = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    private readonly ListView lifecycleList = new() { SelectionMode = ListViewSelectionMode.None, MaxHeight = 150 };

    internal HistoricalProcessesWindow(ProcessHistorySelection selection, string systemSummary, ProcessTimeline? timeline = null)
    {
        this.selection = selection; this.timeline = timeline;
        Title = Loc.T("Historické procesy · NKS Task Manager"); AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico")); AppWindow.ResizeDip(1000, 640);
        Appearance.Attach(this, root);
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            root.RowDefinitions.Add(new RowDefinition { Height = height });

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(when); header.Children.Add(origin); header.Children.Add(system); header.Children.Add(gaps); header.Children.Add(info);
        AutomationProperties.SetName(info, Loc.T("Podrobnosti o uchovaných datech"));
        AutomationProperties.SetAutomationId(origin, "historical-source");
        Closed += (_, _) => closed = true;
        root.Children.Add(header);

        var bar = new Grid { ColumnSpacing = 12 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); bar.ColumnDefinitions.Add(new ColumnDefinition());
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var value in new[] { ProcessHistoryMetric.Cpu, ProcessHistoryMetric.Memory, ProcessHistoryMetric.Io, ProcessHistoryMetric.Network }) {
            var button = Command(value switch { ProcessHistoryMetric.Cpu => "CPU", ProcessHistoryMetric.Memory => "RAM", ProcessHistoryMetric.Io => "I/O", _ => Loc.T("Síť") });
            ToolTipService.SetToolTip(button, value switch { ProcessHistoryMetric.Cpu => Loc.T("Řadit podle CPU"), ProcessHistoryMetric.Memory => Loc.T("Řadit podle pracovní sady"),
                ProcessHistoryMetric.Io => Loc.T("Řadit podle procesového I/O"), _ => Loc.T("Řadit podle síťového provozu") });
            button.Click += (_, _) => { metric = value; ShowRows(); }; metricButtons.Add(value, button); modes.Children.Add(button);
        }
        bar.Children.Add(modes);
        count.HorizontalAlignment = HorizontalAlignment.Right; count.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(count, 1); bar.Children.Add(count);
        Grid.SetRow(bar, 1); root.Children.Add(bar);

        var table = new Grid { MinWidth = 880 }; table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); table.RowDefinitions.Add(new RowDefinition());
        var headings = new Grid { Padding = new Thickness(10, 6, 10, 6), ColumnSpacing = 12, Background = Display.Brush(0x1d252a) };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(70), new GridLength(120), new GridLength(150), new GridLength(150), new GridLength(120), new GridLength(120) }) headings.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var hints = new[] { "", Loc.T("Původní PID"), "", Loc.T("Pracovní sada"), ProcessNetwork.IoHelp, ProcessNetwork.Help, "" };
        for (int i = 0; i < headingLabels.Length; ++i) {
            var label = headingLabels[i] = Text("", 12, 0x95a4ad); if (i > 0) label.HorizontalAlignment = HorizontalAlignment.Right;
            if (hints[i].Length > 0) ToolTipService.SetToolTip(label, hints[i]);
            Grid.SetColumn(label, i); headings.Children.Add(label);
        }
        table.Children.Add(headings); list.ItemsSource = rows; list.ItemTemplate = templates["HistoricalProcess"].As<DataTemplate>();
        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 30d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); list.ItemContainerStyle = style;
        Grid.SetRow(list, 1); table.Children.Add(list);
        var scroll = new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        scroll.SizeChanged += (_, args) => table.Width = Math.Max(880, args.NewSize.Width);
        Grid.SetRow(scroll, 2); root.Children.Add(scroll);
        selected.TextTrimming = TextTrimming.CharacterEllipsis; selected.TextWrapping = TextWrapping.NoWrap;
        Grid.SetRow(selected, 3); root.Children.Add(selected);
        AutomationProperties.SetName(list, Loc.T("Neměnné historické procesové vzorky")); AutomationProperties.SetAutomationId(list, "historical-processes-list");
        AutomationProperties.SetName(selected, Loc.T("Původní identita a čas vybraného historického procesu"));
        list.SelectionChanged += (_, _) => ShowSelected();
        lifecycle.Content = lifecycleList; Grid.SetRow(lifecycle, 4); root.Children.Add(lifecycle);
        AutomationProperties.SetAutomationId(lifecycleList, "historical-lifecycle-list"); AutomationProperties.SetAutomationId(lifecycle, "historical-lifecycle");
        Content = root; ShowSelection(selection, systemSummary);
    }

    internal void ShowSelection(ProcessHistorySelection value, string systemSummary)
    {
        stored = null; origin.Text = Loc.T("z paměti"); ToolTipService.SetToolTip(origin, null);
        selection = value; system.Text = systemSummary; system.Visibility = systemSummary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        when.Text = value.FrameCount == 0 ? Loc.T("Žádný zachycený snímek") : value.Point
            ? ProcessHistoryText.Time(value.FirstSelectedNs, value.FirstWallTimeUnixNs) + "  ·  " + Loc.F("{0} od kurzoru", (value.PointOffsetNs > 0 ? "+" : "") + Display.Number(value.PointOffsetNs / 1_000_000d, " ms", 0))
            : ProcessHistoryText.Time(value.FirstSelectedNs, value.FirstWallTimeUnixNs) + " – " + ProcessHistoryText.Time(value.LastSelectedNs, value.LastWallTimeUnixNs) + "  ·  " + string.Format(Loc.Culture, MainWindow.PluralForm(value.FrameCount, Loc.T("{0} snímek"), Loc.T("{0} snímky"), Loc.T("{0} snímků")), value.FrameCount);
        gaps.Text = value.GapCount == 0 ? "" : Loc.F("⚠ {0} {1} v záznamu", value.GapCount, MainWindow.PluralForm(value.GapCount, Loc.T("mezera"), Loc.T("mezery"), Loc.T("mezer")));
        gaps.Visibility = value.GapCount == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(gaps, value.Gaps.Count == 0 ? null : string.Join("\n", value.Gaps.Take(8).Select(gap => ProcessHistoryText.Mono(gap.BeforeNs) + " → " + ProcessHistoryText.Mono(gap.AfterNs)))
            + Loc.F("\nZnámé vynechané revize předání: {0}", value.KnownMissingRevisions));
        ToolTipService.SetToolTip(info, value.Notice
            + Loc.F("\nUloženo {0} z {1} řádků. Každý snímek ukládá jen 8 procesů s nejvyšším CPU, 8 s nejvyšší RAM, 8 s nejvyšším I/O a 8 s největším síťovým provozem.", value.StoredRows, value.OriginalRows)
            + (value.FrameCount == 0 ? "" : Loc.F("\nVe snímku bylo původně {0}–{1} procesů.", value.MinimumOriginalCount, value.MaximumOriginalCount))
            + Loc.F("\nUchovaný rozsah {0} – {1}: {2} snímků, {3} řádků, {4} ze 4 MiB.", ProcessHistoryText.Mono(value.FirstRetainedNs), ProcessHistoryText.Mono(value.LastRetainedNs),
                value.RetainedFrames, value.RetainedRows, Display.Number(value.AccountedBytes / 1048576d, "", 2))
            + Loc.F("\nVytěsněno {0} snímků ({1} řádků).", value.EvictedFrames, value.EvictedRows)
            + (value.DeliverySequenceUnknown ? Loc.T("\nÚplnost číslování předání nelze určit.") : "")
            + (ProcessNetwork.DiskSource == ProcessDiskSource.Snapshot
                ? Loc.T("\nČtení a zápis procesu jsou bajty na discích a k jednotlivému disku se nepřiřazují. Síť je zvlášť: bez práv správce příjem a odeslání dohromady, se správcem zvlášť a zpožděná asi o 5 s. Úplnost původního sběru nelze potvrdit.")
                : Loc.T("\nObecné I/O procesu se nepřiřazuje k disku, síti ani GPU. Síť je zvlášť: bez práv správce příjem a odeslání dohromady, se správcem zvlášť a zpožděná asi o 5 s. Úplnost původního sběru nelze potvrdit.")));
        ShowRows(); ShowLifecycle();
    }

    /// <summary>Starts and ends of processes inside the selected range, from the application's process timeline; the range edges are wall-clock times of the first and last selected snapshot.</summary>
    private void ShowLifecycle()
    {
        var value = selection;
        if (timeline is null || value.Point || value.FrameCount == 0 || value.FirstWallTimeUnixNs <= 0 || value.LastWallTimeUnixNs <= 0) { lifecycle.Visibility = Visibility.Collapsed; return; }
        var from = DateTimeOffset.FromUnixTimeMilliseconds(value.FirstWallTimeUnixNs / 1_000_000).LocalDateTime;
        var to = DateTimeOffset.FromUnixTimeMilliseconds(value.LastWallTimeUnixNs / 1_000_000).LocalDateTime;
        var events = ProcessEventRow.Build(timeline.Entries, ProcessEventFilter.All, "", new()).Where(row => row.When >= from && row.When <= to).ToArray();
        lifecycle.Header = Text(Loc.F("Spuštěné a ukončené v úseku: {0}", events.Length), 12, 0xe9eef0);
        lifecycleList.ItemsSource = events.Length == 0 ? [Loc.T("V úseku se nespustil ani neukončil žádný proces.")]
            : events.Select(row => row.TimeText + "  " + row.EventText + "  " + row.NameText + " (PID " + row.PidText + ")  ·  "
                + (row.Started ? Loc.T("rodič") + " " + row.ParentText : row.DurationText + (row.ExitText == "—" ? "" : "  ·  " + Loc.T("kód") + " " + row.ExitText))).ToArray();
        lifecycle.Visibility = Visibility.Visible;
    }

    /// <summary>A moment or a stretch asked from the history on disk, with what its worker has answered so far.</summary>
    private sealed class StoredView(HistoryDisk disk, long startMs, long endMs, long toleranceMs)
    {
        internal HistoryDisk Disk => disk;
        internal long StartMs => startMs;
        internal long EndMs => endMs;
        internal long ToleranceMs => toleranceMs;
        internal bool Point => startMs == endMs;
        internal readonly Dictionary<ProcessHistoryMetric, HistoryProcessResult?> Ranked = [];
        internal readonly HashSet<ProcessHistoryMetric> Loading = [];
        internal HistoryProcessResult? Frame;
        internal HistoryGap[] Gaps = [];
        internal bool Ready, Failed;
        /// <summary>True while the answer for the metric is still on its way, so that an empty table means nothing yet.</summary>
        internal bool Reading(ProcessHistoryMetric metric) => !Failed && (!Ready || Loading.Contains(metric));
    }

    private static int[] StoredMetrics(ProcessHistoryMetric metric) => metric switch {
        ProcessHistoryMetric.Memory => [HistoryDisk.WorkingSet], ProcessHistoryMetric.Io => [HistoryDisk.Read, HistoryDisk.Write],
        ProcessHistoryMetric.Network => [HistoryDisk.Network], _ => [HistoryDisk.Cpu]
    };

    /// <summary>
    /// Shows a moment or a stretch that memory no longer holds from its start, from the history on disk. Times are
    /// milliseconds since 1970. The store is read on its worker; the window says that it reads until the answer is in.
    /// When the disk has no frame for what was asked, the frames that <paramref name="memory"/> holds of it are shown
    /// instead, and the header names that source and why.
    /// </summary>
    internal async void ShowStored(HistoryDisk disk, long startMs, long endMs, long toleranceMs, ProcessHistorySelection? memory = null, string memorySummary = "")
    {
        var view = new StoredView(disk, Math.Min(startMs, endMs), Math.Max(startMs, endMs), toleranceMs);
        stored = view; origin.Text = Loc.T("z historie na disku"); ToolTipService.SetToolTip(origin, null);
        system.Visibility = gaps.Visibility = lifecycle.Visibility = Visibility.Collapsed;
        when.Text = Loc.T("Čtu historii z disku…");
        ShowRows();
        try {
            if (view.Point) {
                view.Frame = await disk.Run(store => store.QueryProcessesAt(view.StartMs, view.ToleranceMs));
                if (view.Frame is null) view.Gaps = await disk.Run(store => store.ReadGaps(Math.Max(0, view.StartMs - view.ToleranceMs), view.StartMs + 1, 0, 8, out _));
            } else {
                view.Gaps = await disk.Run(store => store.ReadGaps(view.StartMs, view.EndMs, 2 * NativeHistoryStore.FrameMilliseconds, 32, out _));
                var wanted = metric;
                view.Ranked[wanted] = await disk.Run(store => HistoryProcesses.Rank(store, view.StartMs, view.EndMs, StoredMetrics(wanted)));
            }
            view.Ready = true;
        } catch (Exception) {
            // The store closed or the disk refused. The header says so, so that an empty table is not read as an idle machine.
            view.Failed = true;
        }
        if (closed || !ReferenceEquals(stored, view)) return;
        bool frames = !view.Failed && (view.Point ? view.Frame is not null : view.Ranked.Values.Any(result => result is not null));
        if (memory is not null && HistoryMoment.Shown(frames, memory.FrameCount) == HistoryMomentSource.Memory) {
            ShowSelection(memory, memorySummary);
            ToolTipService.SetToolTip(origin, view.Failed ? Loc.T("Historii z disku se nepodařilo přečíst.")
                : Loc.T("V historii na disku pro tento úsek nic není. Zobrazená je část, kterou ještě drží paměť."));
            return;
        }
        ShowStoredHeader(view); ShowRows();
    }

    /// <summary>Asks the store for the ranking by a metric the user switched to.</summary>
    private async void LoadStoredRanking(StoredView view, ProcessHistoryMetric wanted)
    {
        view.Ranked[wanted] = null; view.Loading.Add(wanted);
        try { view.Ranked[wanted] = await view.Disk.Run(store => HistoryProcesses.Rank(store, view.StartMs, view.EndMs, StoredMetrics(wanted))); }
        catch (Exception) { view.Failed = true; }
        view.Loading.Remove(wanted);
        if (closed || !ReferenceEquals(stored, view)) return;
        ShowStoredHeader(view);
        if (metric == wanted) ShowRows();
    }

    private void ShowStoredHeader(StoredView view)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string Moment(long time) => HistoryRange.Moment(time, now, true);
        var ranked = view.Ranked.Values.FirstOrDefault(result => result is not null);
        when.Text = view.Failed ? Loc.T("Historii z disku se nepodařilo přečíst.")
            : view.Point ? view.Frame is { } frame ? Moment(frame.StartMs) + "  ·  " + Loc.F("průměr za {0}", HistoryRange.Duration(frame.EndMs - frame.StartMs))
                : Loc.T("Žádný zachycený snímek") + (view.Gaps.Length > 0 ? "  ·  " + HistoryGaps.Reason(view.Gaps[^1].Reason) : "")
            : Moment(view.StartMs) + " – " + Moment(view.EndMs) + (ranked is null ? "" : "  ·  "
                + string.Format(Loc.Culture, MainWindow.PluralForm(ranked.Frames, Loc.T("{0} snímek"), Loc.T("{0} snímky"), Loc.T("{0} snímků")), ranked.Frames));
        bool holes = !view.Point && !view.Failed && view.Gaps.Length > 0;
        gaps.Text = holes ? Loc.F("⚠ {0} {1} v záznamu", view.Gaps.Length, MainWindow.PluralForm(view.Gaps.Length, Loc.T("mezera"), Loc.T("mezery"), Loc.T("mezer"))) : "";
        gaps.Visibility = holes ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(gaps, holes ? string.Join("\n", view.Gaps.Take(8).Select(gap => Moment(gap.StartMs) + " – " + Moment(gap.EndMs) + "  ·  " + HistoryGaps.Reason(gap.Reason))) : null);
        ToolTipService.SetToolTip(info, Loc.T("Zdroj je historie na disku. Snímek po 5 s drží průměr a nejvyšší vzorek jen nejvytíženějších procesů: 8 podle CPU, 8 podle RAM, 8 podle I/O a 8 podle sítě. Dny starší než týden jsou sloučené do snímků po 60 s.")
            + (ranked is { Truncated: true } ? "\n" + Loc.T("V úseku je víc procesů, než jeden dotaz pojme; pořadí není úplné.") : ""));
    }

    private void ShowStoredRows(StoredView view)
    {
        bool point = view.Point;
        string[] names = point ? [Loc.T("Proces"), "PID", "CPU", "RAM", "I/O", Loc.T("Síť"), Loc.T("Čas")]
            : [Loc.T("Proces"), "PID", Loc.T("CPU Ø / max"), Loc.T("RAM Ø / max"), Loc.T("I/O Ø / max"), Loc.T("Síť Ø / max"), Loc.T("Přítomnost")];
        for (int i = 0; i < names.Length; ++i) headingLabels[i].Text = names[i];
        ToolTipService.SetToolTip(headingLabels[6], point ? Loc.T("Začátek zaznamenaného snímku") : Loc.T("Jak dlouho byl proces v úseku mezi zaznamenanými"));
        if (!point && view.Ready && !view.Ranked.ContainsKey(metric)) LoadStoredRanking(view, metric);
        var result = point ? view.Frame : view.Ranked.GetValueOrDefault(metric);
        if (result is null) rows.Replace([]);
        else {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var used = StoredMetrics(metric);
            double Score(HistoryProcessRecord record) => used.All(index => HistoryProcesses.Value(record, result.Metrics, index) is not null)
                ? used.Sum(index => HistoryProcesses.Value(record, result.Metrics, index) ?? 0) : double.NegativeInfinity;
            // A stretch comes ranked by the store; the processes of one frame are ordered here by the chosen metric.
            var ordered = point ? result.Processes.Where(record => double.IsFinite(Score(record))).OrderByDescending(Score) : result.Processes.AsEnumerable();
            rows.Replace(ordered.Select(record => new ProcessHistoryRow(record, result.Metrics, point,
                point ? HistoryRange.Moment(result.StartMs, now, true) : HistoryRange.Duration((long)Math.Min(record.PresenceMs, long.MaxValue)))));
        }
        count.Text = rows.Count == 0 ? "" : string.Format(Loc.Culture, MainWindow.PluralForm(rows.Count, Loc.T("{0} proces"), Loc.T("{0} procesy"), Loc.T("{0} procesů")), rows.Count);
        ToolTipService.SetToolTip(list, point ? Loc.T("Procesy zaznamenaného snímku; hodnoty jsou průměr za snímek.")
            : Loc.T("Průměr a nejvyšší vzorek ze zaznamenaných snímků. Nahoře je proces, který v úseku spotřeboval nejvíc."));
        foreach (var (kind, button) in metricButtons) button.Background = Display.Brush(kind == metric ? 0x28343bu : 0x1d252au);
        if (rows.Count > 0) list.SelectedIndex = 0; else ShowSelected();
    }

    private static string StoredDetail(HistoryProcessRecord record, ushort[] metrics)
    {
        string Line(string name, int metric, double scale, string unit, int decimals) => HistoryProcesses.Value(record, metrics, metric) is not { } average ? name + ": " + Loc.T("nedostupné")
            : name + ": Ø " + Display.Number(average / scale, unit, decimals) + " · max " + Display.Number((HistoryProcesses.Value(record, metrics, metric, true) ?? average) / scale, unit, decimals);
        return record.Name + "\n" + Loc.F("Původní PID: {0}", record.Identity.Pid) + "\nBoot: " + record.Identity.Boot.High.ToString("X16") + record.Identity.Boot.Low.ToString("X16")
            + "\n" + Loc.F("Druh generace: {0} · hodnota {1}", record.Identity.Kind, record.Identity.Generation)
            + "\n" + Loc.F("Přítomnost mezi zaznamenanými: {0} · vzorků {1}", HistoryRange.Duration((long)Math.Min(record.PresenceMs, long.MaxValue)), record.Samples)
            + "\n" + Line("CPU", HistoryDisk.Cpu, 1, " %", 1) + "\n" + Line(Loc.T("Pracovní sada"), HistoryDisk.WorkingSet, 1048576, " MiB", 1)
            + "\n" + Line(Loc.T("Soukromá paměť"), HistoryDisk.PrivateBytes, 1048576, " MiB", 1) + "\n" + Line(Loc.T("Čtení I/O"), HistoryDisk.Read, 1048576, " MiB/s", 2)
            + "\n" + Line(Loc.T("Zápis I/O"), HistoryDisk.Write, 1048576, " MiB/s", 2) + "\n" + Line(Loc.T("Síť"), HistoryDisk.Network, 125000, " Mb/s", 2);
    }

    private void ShowRows()
    {
        if (stored is { } view) { ShowStoredRows(view); return; }
        bool point = selection.Point;
        string[] names = point ? [Loc.T("Proces"), "PID", "CPU", "RAM", "I/O", Loc.T("Síť"), Loc.T("Čas")]
            : [Loc.T("Proces"), "PID", Loc.T("CPU Ø / max"), Loc.T("RAM Ø / max"), Loc.T("I/O Ø / max"), Loc.T("Síť Ø / max"), Loc.T("Snímky")];
        for (int i = 0; i < names.Length; ++i) headingLabels[i].Text = names[i];
        ToolTipService.SetToolTip(headingLabels[6], point ? Loc.T("Skutečný čas vzorku") : Loc.T("V kolika snímcích úseku se proces objevil"));
        if (point) rows.Replace(selection.Rows(metric).Select(sample => new ProcessHistoryRow(sample)));
        else rows.Replace(selection.Summaries.OrderByDescending(summary => summary.Total(metric)).Select(summary => new ProcessHistoryRow(summary, selection.FrameCount)));
        count.Text = rows.Count == 0 ? "" : point ? Loc.F("{0} z {1} procesů", rows.Count, selection.MaximumOriginalCount) : string.Format(Loc.Culture, MainWindow.PluralForm(rows.Count, Loc.T("{0} proces"), Loc.T("{0} procesy"), Loc.T("{0} procesů")), rows.Count);
        ToolTipService.SetToolTip(list, point ? Loc.T("Všechny zachycené řádky nejbližšího snímku.") : Loc.T("Průměr a maximum z uložených vzorků. Nahoře je proces, který v úseku spotřeboval nejvíc."));
        foreach (var (kind, button) in metricButtons) button.Background = Display.Brush(kind == metric ? 0x28343bu : 0x1d252au);
        if (rows.Count > 0) list.SelectedIndex = 0; else ShowSelected();
    }

    private void ShowSelected()
    {
        if (list.SelectedItem is ProcessHistoryRow { Stored: { } record } read) {
            selected.Text = record.Name + "  ·  PID " + record.Identity.Pid + "  ·  " + Loc.T("z historie na disku");
            ToolTipService.SetToolTip(selected, StoredDetail(record, read.StoredMetrics));
        } else if (list.SelectedItem is ProcessHistoryRow { Sample: { } sample } row) {
            string seen = row.Summary is { } summary && summary.Samples > 1
                ? ProcessHistoryText.Time(summary.First.TimeNs, summary.First.WallTimeUnixNs) + " – " + ProcessHistoryText.Time(sample.TimeNs, sample.WallTimeUnixNs)
                : ProcessHistoryText.Time(sample.TimeNs, sample.WallTimeUnixNs);
            selected.Text = sample.Name + "  ·  PID " + sample.Key.Pid + "  ·  " + seen + (sample.Late ? Loc.T("  ·  opožděný vzorek") : "");
            ToolTipService.SetToolTip(selected, ProcessHistoryText.Detail(sample));
        } else {
            // While the store is being read, the header says so and an empty table means nothing yet.
            selected.Text = rows.Count == 0 && stored?.Reading(metric) != true ? Loc.T("Pro tento výběr nejsou zachycené platné hodnoty zvolené metriky.") : "";
            ToolTipService.SetToolTip(selected, null);
        }
    }

    private static TextBlock Text(string value, double size, uint color) => new() { Text = value, FontFamily = UiTypography.Font, FontSize = size,
        Foreground = Display.Brush(color), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private static Button Command(string text) => new() { Content = text, FontFamily = UiTypography.Font, FontSize = 12, MinHeight = 0, Height = 28, MinWidth = 56, Padding = new Thickness(12, 0, 12, 0), Background = Display.Brush(0x1d252a) };
}
