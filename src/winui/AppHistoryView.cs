using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The start Task Manager calls "delete usage history": SRUM keeps its records, only the shown period begins at this time.
/// Kept in the user's NksTaskMgr folder like the other settings.
/// </summary>
internal static class AppHistoryReset
{
    private static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr", "apphistory.txt");

    internal static DateTime? Read()
    {
        try {
            // The file sits in a folder any program of the user can write, so its size is checked before it is read.
            return new FileInfo(path) is { Exists: true, Length: <= 32 } && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool Write(DateTime utc) => SettingsFile.Write(path, utc.Ticks.ToString(CultureInfo.InvariantCulture));
}

public sealed partial class MainWindow
{
    private readonly Button appHistoryNav = Button(Loc.T("Historie")), appHistoryReload = Button(Loc.T("Obnovit")),
        appHistoryReset = Button(Loc.T("Odstranit historii využití"));
    private readonly Grid appHistoryPage = new();
    private readonly StackPanel appHistoryInfo = new() { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel appHistoryCommands = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private Border appHistoryCard = new();
    private readonly ListView appHistoryList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
    private readonly TextBlock appHistorySince = Label("", 11, 0x95a4ad), appHistoryStatus = Label("", 11, 0x95a4ad), appHistoryEmpty = Label("", 12, 0x95a4ad);
    private readonly List<Button> appHistoryHeaders = [];
    // Held for the window's lifetime: the compiled bindings of the row template live in this object.
    private readonly AppHistoryTemplates appHistoryTemplates = new();
    private AppHistoryRow[] appHistoryRows = [];
    private Task? appHistoryLoad;
    private int appHistorySortColumn = 1;
    private bool appHistorySortDescending = true, appHistoryOutdated;
    private static readonly GridLength[] AppHistoryColumns = [new(1, GridUnitType.Star), new(96), new(110), new(110)];

    private void BuildAppHistory()
    {
        ToolTipService.SetToolTip(appHistoryNav, Loc.T("Zaznamenaná historie prostředků a využití po aplikacích"));
        appHistoryNav.Click += (_, _) => ShowView(DesktopView.AppHistory);
        appHistoryPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) }); appHistoryPage.RowDefinitions.Add(new RowDefinition());
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition()); toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (button, resources, id, tip) in new[] { (historyPageResourcesButton, true, "history-page-resources", Loc.T("Zaznamenané využití prostředků v čase a procesy vybraného okamžiku")),
                     (historyPageAppsButton, false, "history-page-apps", Loc.T("Využití procesoru a sítě po aplikacích za posledních 30 dní")) }) {
            button.Height = 28; button.Click += (_, _) => ChooseHistoryPage(resources); pages.Children.Add(button);
            AutomationProperties.SetAutomationId(button, id); ToolTipService.SetToolTip(button, tip);
        }
        left.Children.Add(pages);
        foreach (var text in new[] { appHistorySince, appHistoryStatus }) { text.VerticalAlignment = VerticalAlignment.Center; appHistoryInfo.Children.Add(text); }
        left.Children.Add(appHistoryInfo);
        AutomationProperties.SetAutomationId(appHistorySince, "apphistory-since"); AutomationProperties.SetAutomationId(appHistoryStatus, "apphistory-status");
        toolbar.Children.Add(left);
        var commands = appHistoryCommands;
        foreach (var button in new[] { appHistoryReset, appHistoryReload }) { button.Height = 28; commands.Children.Add(button); }
        appHistoryReload.Click += (_, _) => ReloadAppHistory();
        appHistoryReset.Click += (_, _) => {
            if (AppHistoryReset.Write(DateTime.UtcNow)) ReloadAppHistory(true);
            else appHistoryStatus.Text = Loc.T("Začátek období nelze uložit.");
        };
        ToolTipService.SetToolTip(appHistoryReset, Loc.T("Období začne teď. Záznamy Windows (SRUM) se nemažou, stejně jako ve Správci úloh Windows."));
        AutomationProperties.SetName(appHistoryReload, Loc.T("Znovu načíst historii aplikací"));
        AutomationProperties.SetAutomationId(appHistoryReload, "apphistory-reload"); AutomationProperties.SetAutomationId(appHistoryReset, "apphistory-reset");
        Grid.SetColumn(commands, 1); toolbar.Children.Add(commands); appHistoryPage.Children.Add(toolbar);

        var table = new Grid(); table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) }); table.RowDefinitions.Add(new RowDefinition());
        var header = new Grid { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 12, BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(0, 0, 0, 1) };
        foreach (var width in AppHistoryColumns) header.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        header.ColumnDefinitions[0].MinWidth = 140;
        string[] tips = ["", Loc.T("Čas CPU jako ve Správci úloh Windows: cykly procesoru, které zaznamenal Windows (SRUM), dělené jmenovitou rychlostí procesoru."),
            Loc.T("Odeslaná a přijatá data, která zaznamenal Windows (SRUM)."), Loc.T("Data přes připojení, která Windows vede jako měřená.")];
        for (int i = 0; i < AppHistoryColumns.Length; ++i) {
            int column = i;
            var button = Button(""); button.BorderThickness = new Thickness(0); button.Padding = new Thickness(0); button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); button.FontSize = 11;
            button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            button.Click += (_, _) => SortAppHistory(column);
            if (tips[i].Length > 0) ToolTipService.SetToolTip(button, tips[i]);
            AutomationProperties.SetAutomationId(button, "apphistory-sort-" + i);
            Grid.SetColumn(button, i); header.Children.Add(button); appHistoryHeaders.Add(button);
        }
        UpdateAppHistoryHeaders();
        table.Children.Add(header);
        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 34d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); appHistoryList.ItemContainerStyle = style;
        appHistoryList.ItemTemplate = (DataTemplate)appHistoryTemplates["AppHistoryRow"];
        AutomationProperties.SetName(appHistoryList, Loc.T("Historie aplikací"));
        AutomationProperties.SetAutomationId(appHistoryList, "apphistory-list");
        Grid.SetRow(appHistoryList, 1); table.Children.Add(appHistoryList);
        appHistoryEmpty.HorizontalAlignment = HorizontalAlignment.Center; appHistoryEmpty.VerticalAlignment = VerticalAlignment.Center;
        appHistoryEmpty.TextWrapping = TextWrapping.Wrap; appHistoryEmpty.IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(appHistoryEmpty, "apphistory-empty");
        Grid.SetRow(appHistoryEmpty, 1); table.Children.Add(appHistoryEmpty);
        var card = appHistoryCard = Card(table); Grid.SetRow(card, 1); appHistoryPage.Children.Add(card);
        var resourcesPage = BuildHistoryResources(); Grid.SetRow(resourcesPage, 1); appHistoryPage.Children.Add(resourcesPage);
        appHistoryPage.Visibility = Visibility.Collapsed; page.Children.Add(appHistoryPage);
    }

    private void ShowAppHistoryPage(bool visible)
    {
        appHistoryPage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MarkNavigation(appHistoryNav, visible);
        if (visible) { ApplyHistoryPage(); SetNavigationSearchText(historyQuery); } else StopHistoryResources();
    }

    /// <summary>
    /// Starts a read unless one is running: SRUM takes seconds to answer and cannot be cancelled, so a second read would only queue in
    /// the service. <paramref name="outdated"/> repeats the read after the running one, whose period no longer applies.
    /// </summary>
    private void ReloadAppHistory(bool outdated = false)
    {
        if (appHistoryLoad is { IsCompleted: false }) { appHistoryOutdated |= outdated; return; }
        appHistoryLoad = LoadAppHistoryAsync();
    }

    private async Task LoadAppHistoryAsync()
    {
        do {
            appHistoryOutdated = false;
            var now = DateTime.UtcNow;
            var start = AppHistory.PeriodStart(now, AppHistoryReset.Read());
            appHistoryStatus.Text = Loc.T("Načítám…");
            if (appHistoryRows.Length == 0) { appHistoryEmpty.Text = Loc.T("Načítám historii aplikací…"); appHistoryEmpty.Visibility = Visibility.Visible; }
            AppHistoryRow[] rows;
            try {
                rows = await Task.Run(() => {
                    var apps = AppHistory.Read(start, now);
                    double? rate = AppHistory.CyclesPerSecond();
                    var paths = GlobalObjectSearchPaths.Capture(CancellationToken.None);
                    return apps.Select(app => new AppHistoryRow(app, rate, paths)).ToArray();
                });
            } catch (Exception error) when (error is Win32Exception or DllNotFoundException or EntryPointNotFoundException) {
                appHistoryRows = []; appHistoryList.ItemsSource = null; appHistoryStatus.Text = "";
                appHistoryEmpty.Text = Loc.F("Historii nelze načíst: {0}", error.Message); appHistoryEmpty.Visibility = Visibility.Visible;
                continue;
            }
            appHistorySince.Text = Loc.F("Využití prostředků od {0} pro aktuální uživatelský účet", start.ToLocalTime().ToString("g", Loc.Culture));
            appHistoryStatus.Text = Plural(rows.Length, "aplikace", "aplikace", "aplikací");
            appHistoryEmpty.Text = Loc.T("Za toto období Windows nezaznamenal žádné využití.");
            appHistoryEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            appHistoryRows = rows;
            RenderAppHistory();
        } while (appHistoryOutdated);
    }

    private void SortAppHistory(int column)
    {
        appHistorySortDescending = appHistorySortColumn == column ? !appHistorySortDescending : column != 0; appHistorySortColumn = column;
        UpdateAppHistoryHeaders(); RenderAppHistory();
    }

    private void RenderAppHistory()
    {
        Comparison<AppHistoryRow> order = appHistorySortColumn switch {
            1 => (a, b) => (a.CpuSeconds ?? -1).CompareTo(b.CpuSeconds ?? -1),
            2 => (a, b) => (a.Usage.Sent + a.Usage.Received).CompareTo(b.Usage.Sent + b.Usage.Received),
            3 => (a, b) => a.Usage.Metered.CompareTo(b.Usage.Metered),
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase)
        };
        int sign = appHistorySortDescending ? -1 : 1;
        var selected = (appHistoryList.SelectedItem as AppHistoryRow)?.Usage;
        Array.Sort(appHistoryRows, (a, b) => { int value = sign * order(a, b); return value != 0 ? value : string.Compare(a.Detail, b.Detail, StringComparison.OrdinalIgnoreCase); });
        string query = historyQuery.Trim();
        var shown = query.Length == 0 ? appHistoryRows.ToArray() : [.. appHistoryRows.Where(row => row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || row.Detail.Contains(query, StringComparison.CurrentCultureIgnoreCase))];
        appHistoryList.ItemsSource = shown;
        // An empty list says whether Windows recorded nothing or the search found nothing.
        if (appHistoryRows.Length > 0) {
            if (shown.Length == 0) appHistoryEmpty.Text = Loc.F("Hledání „{0}“ nic nenašlo.", query);
            appHistoryEmpty.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (selected is not null)
            appHistoryList.SelectedItem = appHistoryRows.FirstOrDefault(row => row.Usage.Kind == selected.Kind && string.Equals(row.Usage.Identity, selected.Identity, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateAppHistoryHeaders()
    {
        string[] names = [Loc.T("Název"), Loc.T("Čas CPU"), Loc.T("Síť"), Loc.T("Měřená síť")];
        for (int i = 0; i < appHistoryHeaders.Count; ++i) {
            string arrow = i == appHistorySortColumn ? appHistorySortDescending ? " ↓" : " ↑" : "";
            appHistoryHeaders[i].Content = names[i] + arrow;
            AutomationProperties.SetName(appHistoryHeaders[i], Loc.F("Řadit podle: {0}", names[i]) + (arrow.Length > 0 ? appHistorySortDescending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : ""));
        }
    }
}
