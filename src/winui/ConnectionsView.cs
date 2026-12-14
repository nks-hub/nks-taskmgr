using System.Buffers.Binary;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;
using Windows.System;
using WinRT;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Spojení a porty: every TCP connection and listener and every UDP endpoint with its owning process. The table is read
/// only while the view is on screen, and an established TCP connection over IPv4 can be closed through the elevated actions.
/// </summary>
public sealed partial class MainWindow
{
    private const double ConnectionRowHeight = 28;
    // Padding, the eight columns at their least width and the seven gaps between them.
    private const double ConnectionTableWidth = 24 + 180 + 62 + 72 + 128 + 58 + 128 + 58 + 96 + 7 * 10;
    private readonly Button connectionsNav = Button(Loc.T("Spojení")), connectionsProtocol = Button(""), connectionsState = Button("");
    private readonly Grid connectionsPage = new();
    private readonly ListView connectionsList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
    private readonly TextBlock connectionsEmpty = Label(Loc.T("Načítám spojení…"), 12, 0x95a4ad);
    private readonly Grid connectionsHeader = new() { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 10 };
    private readonly List<Button> connectionHeaders = [];
    // Held for the window's lifetime: the compiled bindings of the row template live in this object.
    private readonly ConnectionTemplates connectionTemplates = new();
    private readonly ConnectionLines connectionLines = [];
    private readonly Dictionary<ConnectionKey, ConnectionLine> connectionsByKey = [];
    private readonly Dictionary<uint, ProcessRow> connectionOwners = [];
    private readonly HashSet<ConnectionKey> connectionKeys = [];
    private readonly List<ConnectionKey> connectionGone = [];
    private readonly List<ConnectionLine> connectionShown = [];
    private Comparison<ConnectionLine>? connectionOrder;
    private ScrollViewer? connectionsScroll;
    private ConnectionFilter connectionFilter;
    private string connectionsQuery = "";
    private int connectionsSortColumn;
    private bool connectionsSortDescending, connectionsClosed;
    // Readings taken over since the window opened, counted up to five and never reset; the rows kept between two visits are
    // replaced by the first reading of the next one.
    private int connectionsReadings;
    // connectionsFailed is set by a reading Windows did not return or that could not be taken over, and cleared by the next
    // one that was. connectionsReading is true from the start of a read until its task ends. connectionsForce asks for one
    // reading in spite of a pause after a connection was closed; the read it starts clears it.
    private bool connectionsFailed, connectionsReading, connectionsForce;
    // Tick counts: when the next read may start (zero means at the next tick) and when the shown reading was taken.
    private long connectionsDue, connectionsTime;
    private static readonly uint ownSession = OwnSession();

    private static uint OwnSession()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return (uint)self.SessionId;
    }

    /// <summary>
    /// True while a paused view may still read. Its first picture is complete after a second reading, which brings the
    /// descriptions the first one asked for, and once the services are loaded; five readings are the limit.
    /// </summary>
    private bool ConnectionsPictureDue => connectionsReadings < 2 || connectionsReadings < 5 && servicesModel is { Time: 0 };

    /// <summary>The full name of a column, for screen readers, tooltips and the copy command.</summary>
    internal static string ConnectionHeading(int column) => column switch {
        0 => Loc.T("Proces"), 1 => "PID", 2 => Loc.T("Protokol"), 3 => Loc.T("Místní adresa"), 4 => Loc.T("Místní port"),
        5 => Loc.T("Vzdálená adresa"), 6 => Loc.T("Vzdálený port"), _ => Loc.T("Stav")
    };

    /// <summary>The text on a heading; each port column stands right of its address, so the word alone fits its narrow heading.</summary>
    internal static string ConnectionHeadingText(int column) => column is 4 or 6 ? Loc.T("Port") : ConnectionHeading(column);

    private static string ConnectionProtocolText(ConnectionProtocolFilter value) => value switch {
        ConnectionProtocolFilter.Tcp => "TCP", ConnectionProtocolFilter.Udp => "UDP", _ => Loc.T("TCP i UDP") };
    private static string ConnectionFamilyText(ConnectionFamilyFilter value) => value switch {
        ConnectionFamilyFilter.Ipv4 => "IPv4", ConnectionFamilyFilter.Ipv6 => "IPv6", _ => Loc.T("IPv4 i IPv6") };
    private static string ConnectionStateText(ConnectionStateFilter value) => value switch {
        ConnectionStateFilter.Listening => Loc.T("Naslouchá"), ConnectionStateFilter.Connected => Loc.T("Připojeno"),
        ConnectionStateFilter.Other => Loc.T("Ostatní"), _ => Loc.T("Všechny stavy") };

    /// <summary>Caption of the protocol filter: what it lets through, or "vše" while it hides nothing.</summary>
    internal static string ConnectionProtocolCaption(ConnectionFilter filter) => Loc.F("Protokol: {0}",
        filter.Protocol == ConnectionProtocolFilter.All && filter.Family == ConnectionFamilyFilter.All ? Loc.T("vše")
        : filter.Family == ConnectionFamilyFilter.All ? ConnectionProtocolText(filter.Protocol)
        : filter.Protocol == ConnectionProtocolFilter.All ? ConnectionFamilyText(filter.Family)
        : ConnectionProtocolText(filter.Protocol) + " · " + ConnectionFamilyText(filter.Family));

    internal static string ConnectionStateCaption(ConnectionFilter filter) =>
        Loc.F("Stav: {0}", filter.State == ConnectionStateFilter.All ? Loc.T("vše") : ConnectionStateText(filter.State));

    private void BuildConnections()
    {
        ToolTipService.SetToolTip(connectionsNav, Loc.T("Otevřené porty a spojení procesů"));
        AutomationProperties.SetAutomationId(connectionsNav, "nav-connections");
        connectionsNav.Click += (_, _) => ShowView(DesktopView.Connections);
        connectionsPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) }); connectionsPage.RowDefinitions.Add(new RowDefinition());
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        BuildConnectionFilters();
        foreach (var button in new[] { connectionsProtocol, connectionsState }) { button.Height = 28; filters.Children.Add(button); }
        connectionsPage.Children.Add(filters);

        var table = new Grid { MinWidth = ConnectionTableWidth };
        table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) }); table.RowDefinitions.Add(new RowDefinition());
        connectionsHeader.BorderBrush = Display.Brush(0x2c363d); connectionsHeader.BorderThickness = new Thickness(0, 0, 0, 1);
        // The same columns as the row template.
        (GridLength Width, double Minimum)[] columns = [(new(3, GridUnitType.Star), 180), (new(62), 0), (new(72), 0), (new(2, GridUnitType.Star), 128),
            (new(58), 0), (new(2, GridUnitType.Star), 128), (new(58), 0), (new(96), 0)];
        for (int i = 0; i < columns.Length; ++i) {
            int column = i;
            connectionsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = columns[i].Width, MinWidth = columns[i].Minimum });
            var button = Button(""); button.BorderThickness = new Thickness(0); button.Padding = new Thickness(i == 0 ? 26 : 0, 0, 0, 0); button.FontSize = 11;
            // Transparent rather than null: a null background lets clicks beside the text fall through.
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = i == 1 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            button.Click += (_, _) => SortConnections(column);
            AutomationProperties.SetAutomationId(button, "connections-sort-" + i);
            if (ConnectionHeadingText(i) != ConnectionHeading(i)) ToolTipService.SetToolTip(button, ConnectionHeading(i));
            Grid.SetColumn(button, i); connectionsHeader.Children.Add(button); connectionHeaders.Add(button);
        }
        UpdateConnectionHeaders();
        table.Children.Add(connectionsHeader);

        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.HeightProperty, ConnectionRowHeight));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, ConnectionRowHeight));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); connectionsList.ItemContainerStyle = style;
        connectionsList.ItemTemplate = connectionTemplates["ConnectionRow"].As<DataTemplate>();
        connectionsList.ItemsSource = connectionLines;
        connectionsList.ContainerContentChanging += (_, args) => {
            if (!args.InRecycleQueue && args.Item is ConnectionLine line) AutomationProperties.SetName(args.ItemContainer, line.AccessibleName);
        };
        connectionsList.DoubleTapped += (_, args) => {
            if (ContextAncestor<ListViewItem>(args.OriginalSource as DependencyObject, connectionsList) is not null
                && connectionsList.SelectedItem is ConnectionLine line) OpenConnectionProcess(line);
        };
        connectionsList.PreviewKeyDown += (_, args) => {
            if (args.Handled || ShortcutModifier(VirtualKey.Menu) || connectionsList.SelectedItem is not ConnectionLine line) return;
            bool control = ShortcutModifier(VirtualKey.Control);
            if (args.Key == VirtualKey.Enter && !control) OpenConnectionProcess(line);
            else if (args.Key == VirtualKey.C && control) CopyText(line.RowText);
            else return;
            args.Handled = true;
        };
        connectionsList.CharacterReceived += (sender, args) => TypeAhead(sender, args);
        connectionsList.ContextRequested += (sender, args) => ConnectionContextRequested(args);
        Closed += (_, _) => connectionsClosed = true;
        AutomationProperties.SetName(connectionsList, Loc.T("Spojení a otevřené porty"));
        AutomationProperties.SetAutomationId(connectionsList, "connections-list");
        Grid.SetRow(connectionsList, 1); table.Children.Add(connectionsList);
        connectionsEmpty.HorizontalAlignment = HorizontalAlignment.Center; connectionsEmpty.VerticalAlignment = VerticalAlignment.Center;
        connectionsEmpty.TextWrapping = TextWrapping.Wrap; connectionsEmpty.IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(connectionsEmpty, "connections-empty");
        Grid.SetRow(connectionsEmpty, 1); table.Children.Add(connectionsEmpty);

        // Below its least width the table scrolls sideways instead of squeezing the addresses.
        var scroll = new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        scroll.SizeChanged += (_, args) => table.Width = Math.Max(ConnectionTableWidth, args.NewSize.Width);
        var card = Card(scroll); Grid.SetRow(card, 1); connectionsPage.Children.Add(card);
        connectionsPage.Visibility = Visibility.Collapsed; page.Children.Add(connectionsPage);
    }

    /// <summary>The two filter buttons; each opens a menu with one choice per group, like the refresh interval.</summary>
    private void BuildConnectionFilters()
    {
        void Choice(MenuFlyout menu, string text, string id, string group, Func<bool> chosen, Action choose)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = group };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => { choose(); ApplyConnectionFilter(); };
            menu.Opening += (_, _) => item.IsChecked = chosen();
            menu.Items.Add(item);
        }
        var protocols = new MenuFlyout();
        foreach (var value in new[] { ConnectionProtocolFilter.All, ConnectionProtocolFilter.Tcp, ConnectionProtocolFilter.Udp })
            Choice(protocols, ConnectionProtocolText(value), "connections-protocol-" + value.ToString().ToLowerInvariant(), "connections-protocol",
                () => connectionFilter.Protocol == value, () => connectionFilter = connectionFilter with { Protocol = value });
        protocols.Items.Add(new MenuFlyoutSeparator());
        foreach (var value in new[] { ConnectionFamilyFilter.All, ConnectionFamilyFilter.Ipv4, ConnectionFamilyFilter.Ipv6 })
            Choice(protocols, ConnectionFamilyText(value), "connections-family-" + value.ToString().ToLowerInvariant(), "connections-family",
                () => connectionFilter.Family == value, () => connectionFilter = connectionFilter with { Family = value });
        connectionsProtocol.Flyout = protocols;
        AutomationProperties.SetAutomationId(connectionsProtocol, "connections-filter-protocol");
        ToolTipService.SetToolTip(connectionsProtocol, Loc.T("Zobrazit jen jeden protokol nebo jednu rodinu adres"));
        var states = new MenuFlyout();
        foreach (var value in new[] { ConnectionStateFilter.All, ConnectionStateFilter.Listening, ConnectionStateFilter.Connected, ConnectionStateFilter.Other })
            Choice(states, ConnectionStateText(value), "connections-state-" + value.ToString().ToLowerInvariant(), "connections-state",
                () => connectionFilter.State == value, () => connectionFilter = connectionFilter with { State = value });
        connectionsState.Flyout = states;
        AutomationProperties.SetAutomationId(connectionsState, "connections-filter-state");
        ToolTipService.SetToolTip(connectionsState, Loc.T("Naslouchá zahrnuje i koncové body UDP, které stav nemají. Ostatní jsou spojení TCP, která se navazují nebo končí."));
        UpdateConnectionFilters();
    }

    private void UpdateConnectionFilters()
    {
        string protocol = ConnectionProtocolCaption(connectionFilter), state = ConnectionStateCaption(connectionFilter);
        connectionsProtocol.Content = protocol; AutomationProperties.SetName(connectionsProtocol, protocol);
        connectionsState.Content = state; AutomationProperties.SetName(connectionsState, state);
        // A filter that hides rows is marked like a selected choice, so a short table is not taken for the whole one.
        connectionsProtocol.Background = connectionFilter.Protocol != ConnectionProtocolFilter.All || connectionFilter.Family != ConnectionFamilyFilter.All ? choiceSelected : choiceIdle;
        connectionsState.Background = connectionFilter.State != ConnectionStateFilter.All ? choiceSelected : choiceIdle;
    }

    private void ApplyConnectionFilter()
    {
        UpdateConnectionFilters(); RebuildConnections();
        // The status bar is a once-a-second text; a changed filter brings its count forward to the next tick.
        nextSecondTick = 0;
    }

    /// <summary>Applies the saved filters and sort; a missing or damaged value shows every row ordered by process.</summary>
    private void RestoreConnections(string? text)
    {
        (connectionFilter, connectionsSortColumn, connectionsSortDescending) = ConnectionTable.Restore(text);
        UpdateConnectionFilters(); UpdateConnectionHeaders();
    }

    private void ShowConnectionsPage(bool visible)
    {
        connectionsPage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MarkNavigation(connectionsNav, visible);
        if (!visible) return;
        // The shared search box filters this view by a text of its own, like the ones of Processes and Services.
        SetNavigationSearchText(connectionsQuery);
        // The picture kept from the last visit is replaced at the next tick.
        connectionsDue = 0;
    }

    private void SetConnectionsQuery(string text)
    {
        if (connectionsQuery == text) return;
        connectionsQuery = text; RebuildConnections();
    }

    private void SortConnections(int column)
    {
        connectionsSortDescending = connectionsSortColumn == column && !connectionsSortDescending; connectionsSortColumn = column;
        UpdateConnectionHeaders(); RebuildConnections();
    }

    private void UpdateConnectionHeaders()
    {
        for (int i = 0; i < connectionHeaders.Count; ++i) {
            string name = ConnectionHeading(i), arrow = i == connectionsSortColumn ? connectionsSortDescending ? " ↓" : " ↑" : "";
            connectionHeaders[i].Content = ConnectionHeadingText(i) + arrow;
            AutomationProperties.SetName(connectionHeaders[i], Loc.F("Řadit podle: {0}", name) + (arrow.Length > 0 ? connectionsSortDescending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : ""));
        }
    }

    /// <summary>
    /// Refreshes the table while the view is on screen. The tables of Windows are read on a pool thread, one read at a time,
    /// at the pace of the other views but at most once a second. A pause holds the last picture; a view that has none yet
    /// still gets its first one, and a closed connection is read once more.
    /// </summary>
    private void TickConnections(bool active)
    {
        if (!active || connectionsReading || model.Paused && !connectionsForce && !ConnectionsPictureDue) return;
        long now = Environment.TickCount64;
        if (now < connectionsDue) return;
        connectionsDue = now + Math.Max(1000u, model.Interval);
        connectionsReading = true; connectionsForce = false;
        _ = ReadConnectionsAsync();
    }

    private async Task ReadConnectionsAsync()
    {
        List<ConnectionEntry>? entries = null;
        try { entries = await Task.Run(ConnectionTable.Read); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        finally { connectionsReading = false; }
        // A view left during the read keeps its last picture; the next visit reads again.
        if (connectionsClosed || view != DesktopView.Connections) return;
        if (entries is null) {
            // Rows already shown stay; the status bar says that they are no longer current.
            connectionsFailed = true; RefreshConnectionsEmpty(); return;
        }
        if (connectionsReadings < 5) ++connectionsReadings;
        bool applied = false;
        try { ApplyConnections(entries); applied = true; }
        finally {
            // A reading that could not be taken over leaves the table as it was, and the status bar must not call it current.
            connectionsFailed = !applied;
            if (applied) connectionsTime = Environment.TickCount64;
        }
    }

    /// <summary>Takes over one reading of the tables: known rows are updated in place, new ones added and ended ones dropped.</summary>
    private void ApplyConnections(List<ConnectionEntry> entries)
    {
        // The name cell follows the name mode, and the hidden process table does not read the descriptions it needs.
        model.DescribeHiddenProcesses();
        connectionOwners.Clear();
        foreach (var row in model.Processes) if (!row.Ended) connectionOwners[row.Key.Pid] = row;
        var keys = ConnectionTable.Keys(entries);
        connectionKeys.Clear();
        bool changed = false;
        for (int i = 0; i < keys.Length; ++i) {
            var entry = entries[i];
            connectionKeys.Add(keys[i]);
            bool added = !connectionsByKey.TryGetValue(keys[i], out var line);
            if (line is null) connectionsByKey.Add(keys[i], line = new ConnectionLine(keys[i], entry));
            var owner = connectionOwners.GetValueOrDefault(entry.Pid);
            bool updated = line.Update(entry, owner, HostedServices(owner));
            // A row on screen is named again for screen readers; one that is not gets its name with its container.
            if (updated && !added && connectionsList.ContainerFromItem(line) is { } container) AutomationProperties.SetName(container, line.AccessibleName);
            changed |= added || updated;
        }
        if (connectionsByKey.Count != connectionKeys.Count) {
            connectionGone.Clear();
            foreach (var key in connectionsByKey.Keys) if (!connectionKeys.Contains(key)) connectionGone.Add(key);
            foreach (var key in connectionGone) connectionsByKey.Remove(key);
            changed = true;
        }
        if (changed) RebuildConnections(); else RefreshConnectionsEmpty();
    }

    /// <summary>The services a shared service host runs, as the service manager reports them; empty for any other process.</summary>
    private string HostedServices(ProcessRow? owner) => owner is not null && servicesModel is not null
        && owner.Name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ? servicesModel.HostedServiceNames(owner.Key.Pid) : "";

    private int CompareConnections(ConnectionLine a, ConnectionLine b)
    {
        int order = connectionsSortColumn == 0 ? ConnectionLine.CompareProcess(a, b) : ConnectionTable.Compare(a.Entry, b.Entry, connectionsSortColumn);
        if (connectionsSortDescending) order = -order;
        return order != 0 ? order : ConnectionTable.Compare(a.Key, b.Key);
    }

    /// <summary>Filters and orders the rows again and brings the list in line; the selected row, the focus and the scroll position stay.</summary>
    private void RebuildConnections()
    {
        connectionShown.Clear();
        foreach (var line in connectionsByKey.Values)
            if (connectionFilter.Includes(line.Entry) && ConnectionTable.Matches(connectionsQuery, line.Entry, line.ProcessText, line.Services, line.LocalText, line.RemoteText))
                connectionShown.Add(line);
        connectionShown.Sort(connectionOrder ??= (a, b) => CompareConnections(a, b));
        var selected = connectionsList.SelectedItem as ConnectionLine;
        bool focused = selected is not null && ReferenceEquals(FocusedConnection(), selected);
        var restoreScroll = PreserveConnectionScroll();
        bool reset = connectionLines.Sync(connectionShown);
        // A row that changed its place was taken out and put back, which dropped its selection.
        if (selected is not null && !ReferenceEquals(connectionsList.SelectedItem, selected) && connectionLines.Contains(selected)) connectionsList.SelectedItem = selected;
        restoreScroll(reset);
        // The list may have moved the focus to a neighbour of the row it lost for a moment.
        if (focused && ReferenceEquals(connectionsList.SelectedItem, selected) && !ReferenceEquals(FocusedConnection(), selected)) {
            connectionsList.UpdateLayout();
            (connectionsList.ContainerFromItem(selected) as Control)?.Focus(FocusState.Programmatic);
        }
        RefreshConnectionsEmpty();
    }

    /// <summary>The row whose container holds the keyboard focus, or null.</summary>
    private ConnectionLine? FocusedConnection()
    {
        // The focus query throws once the window's XamlRoot is gone.
        try {
            return root.XamlRoot is { } xaml && ContextAncestor<ListViewItem>(FocusManager.GetFocusedElement(xaml) as DependencyObject, connectionsList) is { } container
                ? connectionsList.ItemFromContainer(container) as ConnectionLine : null;
        } catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// Remembers the first row on screen and returns the step that scrolls it back to where it was; after a reset of the list
    /// the step lays the list out first, because the offset still reads as before the reset until then.
    /// </summary>
    private Action<bool> PreserveConnectionScroll()
    {
        var scroll = connectionsScroll ??= Descendant<ScrollViewer>(connectionsList);
        double offset = scroll?.VerticalOffset ?? 0;
        int index = (int)(offset / ConnectionRowHeight);
        var anchor = index < connectionLines.Count ? connectionLines[index] : null;
        double remainder = offset % ConnectionRowHeight;
        return reset => {
            if (scroll is null || anchor is null) return;
            int current = connectionLines.IndexOf(anchor);
            double target = current >= 0 ? current * ConnectionRowHeight + remainder : offset;
            if (reset) connectionsList.UpdateLayout();
            if (Math.Abs(target - scroll.VerticalOffset) < 0.5) return;
            if (!reset) connectionsList.UpdateLayout();
            scroll.ChangeView(null, target, null, true);
        };
    }

    private void RefreshConnectionsEmpty()
    {
        string text = connectionLines.Count > 0 ? ""
            : connectionsReadings == 0 ? connectionsFailed ? Loc.T("Tabulky spojení Windows nejdou přečíst.") : Loc.T("Načítám spojení…")
            : connectionsQuery.Trim().Length > 0 ? Loc.F("Hledání „{0}“ nic nenašlo. Esc v poli hledání ho vymaže.", connectionsQuery.Trim())
            : connectionFilter != default ? Loc.T("Žádný řádek neodpovídá filtru.") : Loc.T("Windows nehlásí žádné spojení ani otevřený port.");
        if (connectionsEmpty.Text == text) return;
        // Announced when it appears, not on every typed letter that only changes the quoted query.
        bool appears = connectionsEmpty.Text.Length == 0 && text.Length > 0;
        connectionsEmpty.Text = text; SetVisible(connectionsEmpty, text.Length > 0);
        if (appears) Announce(connectionsEmpty, AutomationLiveSetting.Polite);
    }

    private string ConnectionsFooter() => TableState.ConnectionFooter(
        model.Paused ? Loc.T("Pozastaveno") : connectionsFailed ? Loc.T("Zastaralá data") : Loc.T("Živá data"),
        connectionLines.Count != connectionsByKey.Count ? connectionLines.Count : null, connectionsByKey.Count,
        connectionsTime != 0 ? Display.Number((Environment.TickCount64 - connectionsTime) / 1000d, " s") : "—");

    /// <summary>Opens Procesy on the owner of the row.</summary>
    private void OpenConnectionProcess(ConnectionLine line)
    {
        if (line.Process is { } owner && model.IsCurrent(owner)) RevealProcess(owner);
        else Note(Loc.T("Proces tohoto řádku už není v seznamu procesů."));
    }

    /// <summary>The column under a point of the header row, which shares its columns with the rows; null between or beside them.</summary>
    private int? ConnectionColumnAt(double x)
    {
        double left = connectionsHeader.Padding.Left;
        for (int i = 0; i < connectionsHeader.ColumnDefinitions.Count; ++i) {
            double width = connectionsHeader.ColumnDefinitions[i].ActualWidth;
            if (x >= left && x < left + width) return i;
            left += width + connectionsHeader.ColumnSpacing;
        }
        return null;
    }

    /// <summary>Why the row cannot be closed from here; null when the request can be sent.</summary>
    private string? ConnectionCloseObstacle(ConnectionLine line) => ConnectionTable.CloseObstacle(line.Entry)
        ?? (line.Process is not { } owner || !Actionable(owner) ? Loc.T("Proces, kterému spojení patří, nejde ověřit, nebo je to systém či NKS sám.")
            : ConnectionTable.ForeignSession(owner.ExtraKnown, owner.Extra.SessionId, ownSession) ? Loc.T("Spojení služeb a procesů jiných relací odsud zavřít nejde.") : null);

    private void ConnectionContextRequested(ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Connections) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        if (ContextRow(connectionsList, args) is not ConnectionLine line) return;
        // A menu opened by the pointer knows the cell under it; one opened from the keyboard has no cell.
        int? cell = args.TryGetPosition(connectionsHeader, out var point) ? ConnectionColumnAt(point.X) : null;
        bool Current() => view == DesktopView.Connections && connectionsByKey.TryGetValue(line.Key, out var current) && ReferenceEquals(current, line);
        var menu = new MenuFlyout();
        menu.Items.Add(ContextItem(Loc.T("Přejít na proces"), "context-connection-process", line.Process is { } owner && model.IsCurrent(owner),
            () => { if (Current()) OpenConnectionProcess(line); }));
        menu.Items.Add(new MenuFlyoutSeparator());
        string? obstacle = ConnectionCloseObstacle(line);
        var close = ContextItem(Loc.T("Zavřít spojení…"), "context-connection-close", obstacle is null, async () => { if (Current()) await CloseConnectionAsync(line); });
        menu.Items.Add(close);
        if (obstacle is not null) {
            // A disabled menu item raises no tooltip, so the reason also stands below the command and in its help text.
            ToolTipService.SetToolTip(close, obstacle); AutomationProperties.SetHelpText(close, obstacle);
            var reason = new MenuFlyoutItem { Text = obstacle, IsEnabled = false };
            AutomationProperties.SetAutomationId(reason, "context-connection-close-reason");
            menu.Items.Add(reason);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        if (cell is int column) {
            // The text is taken as it stood when the menu opened: the value the pointer was on.
            string shown = line.CellText(column);
            menu.Items.Add(ContextItem(Loc.F("Kopírovat „{0}“", ConnectionHeading(column)), "context-copy-cell", shown.Length > 0, () => CopyText(shown)));
        }
        var copy = new MenuFlyoutSubItem { Text = Loc.T("Kopírovat") };
        AutomationProperties.SetAutomationId(copy, "context-connection-copy");
        string local = line.LocalText, remote = line.RemoteText, row = line.RowText;
        copy.Items.Add(ContextItem(Loc.T("Řádek (Ctrl+C)"), "context-connection-copy-row", true, () => CopyText(row)));
        copy.Items.Add(ContextItem(Loc.T("Místní adresa"), "context-connection-copy-local", true, () => CopyText(local)));
        copy.Items.Add(ContextItem(Loc.T("Vzdálená adresa"), "context-connection-copy-remote", remote.Length > 0, () => CopyText(remote)));
        menu.Items.Add(copy);
        ShowContextMenu(menu, connectionsList, args);
    }

    /// <summary>
    /// Asks before closing and sends the request: through the worker when this copy runs as administrator, through the
    /// elevation broker otherwise. The answer is shown as the worker gives it; a refusal by Windows keeps its error.
    /// </summary>
    private async Task CloseConnectionAsync(ConnectionLine line)
    {
        // Only one ContentDialog may be open; the guard of the shortcuts overview keeps the other dialogs away meanwhile.
        if (shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy || processActionsClosed) return;
        if (ConnectionCloseObstacle(line) is not null || line.Process is not { } owner) return;
        if (processActionsClient.IsBusy || elevationBrokerClient.IsBusy) {
            Note(Loc.T("Čekám na ukončení vlastního pracovníka nebo požadavku se zvýšenými právy. Neopakujte akci.")); return;
        }
        shortcutsOpen = true;
        using var operation = new CancellationTokenSource(); processActionOperation = operation;
        try {
            // Without elevation only the signed broker can ask Windows; a build without it offers the restart as administrator.
            if (!RunningElevated && !PublisherTrust.IsConfigured(PublisherPolicy.Broker)) {
                await OfferRestartElevatedAsync(Loc.T("Spojení může zavřít jen správce.")); return;
            }
            var entry = line.Entry;
            var content = new StackPanel { Spacing = 10, MinWidth = 280 };
            content.Children.Add(ActionText(Loc.T("Windows spojení zruší hned. Programy na obou stranách dostanou chybu a neodeslaná data se ztratí.")));
            content.Children.Add(ActionText(ActionTargetName(owner), 0xe9eef0));
            var ends = ActionText(line.Ends, 0xe9eef0); ends.FontFamily = UiTypography.Mono; content.Children.Add(ends);
            if (!RunningElevated) content.Children.Add(ActionText(Loc.T("Vyžaduje práva správce: následuje UAC a vlastní potvrzení.")));
            var dialog = ActionDialog(Loc.T("Zavřít spojení"), content); dialog.PrimaryButtonText = Loc.T("Zavřít spojení"); dialog.CloseButtonText = Loc.T("Zrušit");
            dialog.DefaultButton = ContentDialogButton.Close;
            processActionDialog = dialog;
            var choice = await dialog.ShowAsync(); processActionDialog = null;
            if (choice != ContentDialogResult.Primary || processActionsClosed) return;
            var (argument, group) = ProcessActionsProtocol.Connection((uint)entry.Local.Value, entry.LocalPort, (uint)entry.Remote.Value, entry.RemotePort);
            // The connection may have ended or changed hands while the dialog was open.
            if (!connectionsByKey.TryGetValue(line.Key, out var current) || !ReferenceEquals(current, line) || line.Entry != entry
                || !ReferenceEquals(line.Process, owner) || ConnectionCloseObstacle(line) is not null || !ProcessActionsProtocol.ConnectionValid(argument, group)) {
                Note(Loc.T("Spojení se mezitím změnilo nebo skončilo. Nic nebylo odesláno.")); return;
            }
            await ExecuteProcessActionAsync(ActionRequest(ProcessActionCommand.CloseConnection, [owner], argument, group), [owner], operation, elevated: !RunningElevated);
            // The table shows the result at the next tick, also while the values are paused.
            connectionsForce = true; connectionsDue = 0;
        } catch (System.Runtime.InteropServices.COMException) {
            // Another dialog opened meanwhile; a further dialog would fail the same way.
            if (!processActionsClosed) Note(processActionDispatched ? Loc.T("Akce byla odeslána, ale výsledek nejde zobrazit, protože je otevřený jiný dialog.")
                : Loc.T("Akci nelze zobrazit, je otevřený jiný dialog. Nic nebylo odesláno."));
        } catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or TimeoutException or OperationCanceledException) {
            if (!processActionsClosed) Note(Loc.F("Spojení se nepodařilo zavřít: {0}", error.Message));
        } finally {
            processActionOperation = null; processActionDialog = null; processActionDispatched = false; shortcutsOpen = false;
        }
    }
}

/// <summary>Checks of the connections view that need no window: its place in the navigation, its texts, its list and its request.</summary>
internal static class ConnectionChecks
{
    internal static unsafe void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const DesktopView connections = DesktopView.Connections;
        Require(LaunchArguments.Parse(["gui", "--view=connections"]) == new LaunchRequest(false, connections) && LaunchArguments.Parse(["gui", "--view=CONNECTIONS"]).View == connections
            && LaunchArguments.Parse(["gui", "--hidden", "--view=Connections"]) == new LaunchRequest(false, connections, true)
            && LaunchArguments.Parse(["gui", "--view=connection"]).View is null && LaunchArguments.Parse(["gui", "--view=connections "]).View is null
            && LaunchArguments.ViewName(connections) == "connections" && LaunchArguments.ViewFromName("connections") == connections,
            "The launch value --view=connections was not parsed, or a similar text was.");
        Require(SessionState.StartView(SessionState.Parse(["view=connections"])) == connections
            && SessionState.StartView(SessionState.Parse(["view=services", "start=connections"])) == connections
            && SessionState.StartView(SessionState.Parse(["view=connections", "start=last"])) == connections, "The view did not survive the session or the start page setting.");
        Require(MainWindow.NavigationOrder is [.., connections] && MainWindow.NavigationOrder.Length == 9 && Array.IndexOf(MainWindow.NavigationOrder, connections) == 8
            && MainWindow.CycleView(DesktopView.AppHistory, 1) == connections && MainWindow.CycleView(connections, 1) == MainWindow.NavigationOrder[0]
            && MainWindow.CycleView(MainWindow.NavigationOrder[0], -1) == connections, "The ninth view is not the last one of the sidebar, of Ctrl+9 and of Ctrl+Tab.");
        Require(TableState.SearchPlaceholder(connections) is { Length: > 0 }, "The search box has no placeholder in the connections view.");
        Require(Enumerable.Range(0, ConnectionTable.ColumnCount).Select(MainWindow.ConnectionHeading).Distinct().Count() == ConnectionTable.ColumnCount
            && MainWindow.ConnectionHeading(1) == "PID" && MainWindow.ConnectionHeadingText(4) == MainWindow.ConnectionHeadingText(6)
            && MainWindow.ConnectionHeadingText(3) == MainWindow.ConnectionHeading(3), "Two columns share a full name, or the port headings are not the short ones.");

        ConnectionFilter all = default;
        string everything = MainWindow.ConnectionProtocolCaption(all);
        Require(everything == Loc.F("Protokol: {0}", Loc.T("vše")) && MainWindow.ConnectionStateCaption(all) == Loc.F("Stav: {0}", Loc.T("vše"))
            && MainWindow.ConnectionProtocolCaption(all with { Protocol = ConnectionProtocolFilter.Tcp }) == Loc.F("Protokol: {0}", "TCP")
            && MainWindow.ConnectionProtocolCaption(all with { Family = ConnectionFamilyFilter.Ipv6 }) == Loc.F("Protokol: {0}", "IPv6")
            && MainWindow.ConnectionProtocolCaption(new(ConnectionProtocolFilter.Udp, ConnectionFamilyFilter.Ipv4, default)) == Loc.F("Protokol: {0}", "UDP · IPv4")
            && MainWindow.ConnectionStateCaption(all with { State = ConnectionStateFilter.Listening }) == Loc.F("Stav: {0}", Loc.T("Naslouchá"))
            && MainWindow.ConnectionStateCaption(all with { State = ConnectionStateFilter.Other }) != MainWindow.ConnectionStateCaption(all),
            "A filter button does not say what it lets through.");

        // Documentation addresses only.
        var local = ProcessSockets.Address.V4([192, 0, 2, 10]); var remote = ProcessSockets.Address.V4([198, 51, 100, 7]);
        var connected = new ConnectionEntry(ConnectionProtocol.Tcp, local, 50000, remote, 8080, ConnectionEntry.Established, 4242);
        var listener = new ConnectionEntry(ConnectionProtocol.Tcp, ProcessSockets.Address.V4([0, 0, 0, 0]), 8080, ProcessSockets.Address.V4([0, 0, 0, 0]), 4660, ConnectionEntry.Listen, 4242);
        byte[] linkLocal = [0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1];
        var udp = new ConnectionEntry(ConnectionProtocol.Udp, ProcessSockets.Address.V6(linkLocal, 12), 5353, new(0, 0, true), 0, 0, 77);
        var keys = ConnectionTable.Keys([connected, listener, udp]);
        var line = new ConnectionLine(keys[0], connected); var listening = new ConnectionLine(keys[1], listener); var datagram = new ConnectionLine(keys[2], udp);
        Require(ConnectionLine.End("192.0.2.10", "50000", false) == "192.0.2.10:50000" && ConnectionLine.End("fe80::1%12", "5353", true) == "[fe80::1%12]:5353"
            && line.Ends == "192.0.2.10:50000 → 198.51.100.7:8080" && listening.Ends == "0.0.0.0:8080" && datagram.Ends == "[fe80::1%12]:5353",
            "The ends of a socket were not written as address and port.");
        Require(datagram.RemoteText == "" && datagram.RemotePortText == "" && datagram.StateText == "" && listening.RemoteText == "" && listening.RemotePortText == ""
            && datagram.RowText == "\t77\tUDPv6\tfe80::1%12\t5353\t\t\t" && listening.RowText == "\t4242\tTCP\t0.0.0.0\t8080\t\t\t" + Loc.T("Naslouchá")
            && line.RowText == "\t4242\tTCP\t192.0.2.10\t50000\t198.51.100.7\t8080\t" + Loc.T("Připojeno"),
            "A row without a remote end or a state showed a zero there, or the copied row lost a cell.");
        Require(Enumerable.Range(0, ConnectionTable.ColumnCount).Select(line.CellText).SequenceEqual(line.RowText.Split('\t'))
            && line.ToString().Contains("PID 4242", StringComparison.Ordinal) && line.ToString().Contains(line.Ends, StringComparison.Ordinal)
            && line.Tip.Contains(line.Ends, StringComparison.Ordinal), "The cells, the screen reader name or the tooltip of a row disagree.");
        Require(ConnectionLine.ProcessLabel("svchost.exe", "Dnscache, NlaSvc") == "svchost.exe · Dnscache, NlaSvc" && ConnectionLine.ProcessLabel("example.exe", "") == "example.exe"
            && ConnectionLine.ProcessLabel("", "Dnscache") == "Dnscache" && ConnectionLine.ProcessLabel("", "") == "", "The services of a host were not added to its name.");
        var changes = new List<string?>(); line.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        Require(!line.Update(connected, null, "") && changes.Count == 0, "An unchanged row announced a change.");
        Require(line.Update(connected with { State = 8 }, null, "") && line.StateText == "CLOSE_WAIT" && changes.Contains(nameof(ConnectionLine.StateText))
            && changes.Contains(nameof(ConnectionLine.Tip)) && !changes.Contains(nameof(ConnectionLine.ProcessText)) && line.Key == keys[0],
            "A changed state did not reach the row, or it changed the key of the row.");
        changes.Clear();
        Require(line.Update(connected with { State = 8 }, null, "Dnscache") && line.ProcessText == "Dnscache" && line.Services == "Dnscache"
            && changes.Contains(nameof(ConnectionLine.ProcessText)) && ConnectionLine.CompareProcess(datagram, line) < 0 && ConnectionLine.CompareProcess(listening, datagram) > 0
            && ConnectionLine.CompareProcess(line, listening) == 0, "The services of a row were not shown, or rows without a process were not ordered by PID.");
        // The name cell follows the process table: the file name, and the description before it in the mode that shows one.
        var host = new ProcessRow(new ProcessKey(new(1, 2), 4242, GenerationKind.CreationTime, 7));
        fixed (char* name = "svchost.exe")
            host.Update(new ProcessInfo { Pid = 4242, Generation = 7, GenerationKind = GenerationKind.CreationTime, Name = new String16 { Data = name, Length = 11 } }, false);
        changes.Clear();
        Require(listening.Update(listener, host, "Dnscache") && ReferenceEquals(listening.Process, host) && listening.ProcessText == "svchost.exe · Dnscache"
            && !listening.Update(listener, host, "Dnscache") && listening.RowText.StartsWith("svchost.exe · Dnscache\t4242\t", StringComparison.Ordinal)
            && ConnectionLine.CompareProcess(listening, line) < 0 && ConnectionLine.CompareProcess(datagram, listening) > 0,
            "The owner of a row was not shown with its services, or a row with a known process did not come first.");
        host.SetQueried(new ProcessFacts.Facts(null, "Host Process", "", "", "", ""), null, false);
        Require(listening.Update(listener, host, "Dnscache") == (host.Description.Length > 0) && listening.ProcessText == host.LabelText + " · Dnscache"
            && listening.ProcessText.EndsWith("svchost.exe · Dnscache", StringComparison.Ordinal), "The name cell does not follow the name mode of the process table.");
        Require(!listening.Update(listener, host, new string("Dnscache".AsSpan())), "The same service names read again were taken for a change.");
        var growing = new LeakReport(LeakKind.Handles, 500, 9000, 600);
        host.SetLeak(growing, false);
        Require(listening.Update(listener, host, "Dnscache") && listening.ProcessText == host.LabelText + " · Dnscache" && listening.ProcessText.Contains(growing.Sign, StringComparison.Ordinal)
            && !listening.Update(listener, host, "Dnscache"), "A leak mark of the owner did not reach the row of its connection.");
        host.SetLeak(null, false);
        Require(listening.Update(listener, host, "Dnscache") && !listening.ProcessText.Contains(growing.Sign, StringComparison.Ordinal),
            "A leak mark that ended stayed on the row of the connection.");

        var lines = new ConnectionLines(); var events = new List<NotifyCollectionChangedAction>();
        lines.CollectionChanged += (_, args) => events.Add(args.Action);
        ConnectionLine[] first = [line, listening, datagram];
        lines.Sync(first);
        Require(lines.SequenceEqual(first) && events.Count == 3 && events.All(action => action == NotifyCollectionChangedAction.Add), "Rows were not added one by one.");
        events.Clear(); lines.Sync(first);
        Require(events.Count == 0, "An unchanged list was published again.");
        lines.Sync([datagram, line, listening]);
        Require(lines.SequenceEqual([datagram, line, listening]) && events is [NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add],
            "A row that changed its place was not taken out and put back: " + string.Join(", ", events));
        events.Clear(); lines.Sync([datagram, listening]);
        Require(lines.SequenceEqual([datagram, listening]) && events is [NotifyCollectionChangedAction.Remove], "An ended row was not removed alone.");
        var many = Enumerable.Range(0, 80).Select(index => new ConnectionLine(keys[0] with { Ordinal = index + 1 }, connected)).ToArray();
        events.Clear(); lines.Sync(many);
        Require(lines.SequenceEqual(many) && events is [NotifyCollectionChangedAction.Reset], "Many changes were not published as one reset.");
        var reversed = Enumerable.Reverse(many).ToArray();
        events.Clear(); lines.Sync(reversed);
        Require(lines.SequenceEqual(reversed) && events is [NotifyCollectionChangedAction.Reset], "A new order of many rows was not published as one reset.");
        // One refresh of a long table: three rows end, three start and one sinks far down.
        var steady = Enumerable.Range(0, 500).Select(index => new ConnectionLine(keys[0] with { Ordinal = 1000 + index }, connected)).ToList();
        lines.Sync(steady);
        var next = steady.ToList(); next.RemoveRange(100, 3);
        next.InsertRange(300, Enumerable.Range(0, 3).Select(index => new ConnectionLine(keys[0] with { Ordinal = 5000 + index }, connected)));
        var sunk = next[10]; next.RemoveAt(10); next.Insert(400, sunk);
        events.Clear(); lines.Sync(next);
        Require(lines.SequenceEqual(next) && events.Count == 8 && events.Count(action => action == NotifyCollectionChangedAction.Remove) == 4
            && events.Count(action => action == NotifyCollectionChangedAction.Add) == 4, "A refresh with few changes was not published as those changes: " + string.Join(", ", events));

        var (argument, group) = ProcessActionsProtocol.Connection((uint)local.Value, 50000, (uint)remote.Value, 8080);
        Require(argument == 0xC6336407_C000020A && group == 0x1F90_C350 && ProcessActionsProtocol.ConnectionValid(argument, group)
            && !ProcessActionsProtocol.ConnectionValid(argument, 50000) && !ProcessActionsProtocol.ConnectionValid(argument, 8080u << 16)
            && !ProcessActionsProtocol.ConnectionValid(argument >> 32 << 32, group) && !ProcessActionsProtocol.ConnectionValid((uint)argument, group),
            "A connection was packed into the request wrongly, or one without an end was accepted.");
        var key = new ProcessKey(new(1, 2), 100, GenerationKind.CreationTime, 7);
        var request = ProcessActionsProtocol.Request(new(ProcessActionCommand.CloseConnection, [new(key, 7)], argument, group));
        Require(request.Length == 112 && BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4)) == 2 && BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(6)) == 13
            && BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(40)) == argument && BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(48)) == group,
            "The request that closes a connection was encoded wrongly.");
        foreach (var broken in new ProcessActionsRequest[] { new(ProcessActionCommand.CloseConnection, [new(key, 7)], argument, 50000),
            new(ProcessActionCommand.CloseConnection, [new(key, 7)], 0, group), new(ProcessActionCommand.CloseConnection, [new(key, 7), new(key with { Pid = 101 }, 7)], argument, group) }) {
            try { ProcessActionsProtocol.Request(broken); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("A request without both ends of the connection or with two processes was encoded.");
        }
        const ProcessActionFlags confirmed = ProcessActionFlags.IdentityVerified | ProcessActionFlags.AliveBefore | ProcessActionFlags.MayHaveApplied
            | ProcessActionFlags.EffectConfirmed | ProcessActionFlags.AliveAfter;
        Require(Answer(request, ProcessActionOutcome.Applied, ProcessActionReason.None, confirmed, 0).Results[0].Outcome == ProcessActionOutcome.Applied,
            "A confirmed close was rejected.");
        var refused = Answer(request, ProcessActionOutcome.Refused, ProcessActionReason.AccessDenied, ProcessActionFlags.IdentityVerified | ProcessActionFlags.AliveBefore, 317).Results[0];
        string refusal = MainWindow.ActionResultText(refused, ProcessActionCommand.CloseConnection);
        Require(refused.Error == 317 && refusal.Contains("317", StringComparison.Ordinal) && refusal.Contains(Loc.T("Akce byla odmítnuta."), StringComparison.Ordinal)
            && !refusal.Contains(Loc.T("Spojení je zavřené, Windows ho už nevede jako navázané."), StringComparison.Ordinal),
            "A refusal by Windows lost its error or read like a success.");
        Require(Answer(request, ProcessActionOutcome.Refused, ProcessActionReason.ConnectionMissing, ProcessActionFlags.IdentityVerified, 1168).Results[0].Reason == ProcessActionReason.ConnectionMissing
            && Answer(request, ProcessActionOutcome.Refused, ProcessActionReason.ConnectionChanged, ProcessActionFlags.IdentityVerified, 1237).Results[0].Reason == ProcessActionReason.ConnectionChanged,
            "The two reasons of this command were rejected.");
        foreach (var (outcome, reason, flags, source) in new[] {
            (ProcessActionOutcome.Applied, ProcessActionReason.None, confirmed & ~ProcessActionFlags.EffectConfirmed, request),
            (ProcessActionOutcome.Refused, ProcessActionReason.ConnectionMissing, ProcessActionFlags.IdentityVerified,
                ProcessActionsProtocol.Request(new(ProcessActionCommand.Terminate, [new(key, 7)]))) }) {
            try { Answer(source, outcome, reason, flags, 0); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("A close without confirmation, or a connection reason on another command, was accepted.");
        }
        App.Trace("Connections view passed: --view=connections, ninth place in the navigation, filter captions, row texts, list updates and the close request");
    }

    private static ProcessActionsBatch Answer(byte[] request, ProcessActionOutcome outcome, ProcessActionReason reason, ProcessActionFlags flags, uint error)
    {
        var header = new byte[64]; request.AsSpan(0, 8).CopyTo(header); request.AsSpan(16, 24).CopyTo(header.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 112); BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)ProcessActionFrame.Results);
        var row = new byte[112]; request.AsSpan(64, 40).CopyTo(row);
        // The observed creation time repeats the requested one, as a worker that verified the identity reports it.
        request.AsSpan(96, 8).CopyTo(row.AsSpan(40));
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(48), (uint)outcome); BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(52), (uint)reason);
        BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(56), error); BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(64), (uint)flags);
        return ProcessActionsProtocol.Response(header, row, request);
    }
}
