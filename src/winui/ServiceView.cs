using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;
using WinRT;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private const double ServiceRowHeight = 28;
    private ServiceModel? servicesModel;
    private readonly Grid servicesPage = new(), serviceWorkspace = new();
    private readonly ListView serviceList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
    private readonly TextBlock serviceCount = Label("", 10, 0x95a4ad), serviceEmpty = Label(Loc.T("Načítám služby…"), 12, 0x95a4ad);
    private readonly List<Button> serviceFilters = [];
    private readonly List<TextBlock> serviceCounters = [];
    private readonly ToggleButton sharedServiceHosts = Choice(Loc.T("Společný PID"));
    private readonly ServiceHostTemplates serviceHostTemplates = new();
    private readonly ScrollViewer serviceDetailScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private bool updatingServices;
    private readonly RowDefinition serviceToolbarHeight = new() { Height = new GridLength(34) };

    private void BuildServices()
    {
        ConfigureServiceActions();
        servicesPage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); servicesPage.RowDefinitions.Add(new RowDefinition());
        var filters = new[] { ServiceFilter.All, ServiceFilter.Running, ServiceFilter.Stopped, ServiceFilter.Other };
        serviceWorkspace.ColumnDefinitions.Add(new ColumnDefinition()); serviceWorkspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
        serviceWorkspace.RowDefinitions.Add(new RowDefinition()); serviceWorkspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        var inventory = new Grid(); inventory.RowDefinitions.Add(serviceToolbarHeight); inventory.RowDefinitions.Add(new RowDefinition());
        var toolbar = new Grid { Padding = new Thickness(16, 0, 16, 0), BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(0, 0, 0, 1) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition()); toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var filter in filters) {
            string caption = filter == ServiceFilter.All ? Loc.T("Všechny") : filter == ServiceFilter.Running ? Loc.T("Běžící") : filter == ServiceFilter.Stopped ? Loc.T("Zastavené") : Loc.T("Ostatní");
            var button = Button("");
            var label = Label(caption, 11, 0x95a4ad); var count = Label("—", 11, 0xe9eef0);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(label); content.Children.Add(count); button.Content = content; serviceCounters.Add(count);
            AutomationProperties.SetName(button, caption);
            button.Height = 27; button.Padding = new Thickness(8, 0, 8, 0); button.FontSize = 11;
            button.Click += (_, _) => UpdateServices(() => servicesModel!.SetFilter(filter)); serviceFilters.Add(button); controls.Children.Add(button);
        }
        sharedServiceHosts.Margin = new Thickness(8, 0, 0, 0); sharedServiceHosts.Padding = new Thickness(8, 0, 8, 0);
        sharedServiceHosts.Checked += (_, _) => { if (!updatingServices) UpdateServices(() => servicesModel!.SetSharedHostsOnly(true)); };
        sharedServiceHosts.Unchecked += (_, _) => { if (!updatingServices) UpdateServices(() => servicesModel!.SetSharedHostsOnly(false)); };
        AutomationProperties.SetName(sharedServiceHosts, Loc.T("Pouze služby se společným hlášeným PID"));
        AutomationProperties.SetAutomationId(sharedServiceHosts, "services-shared-hosts");
        ToolTipService.SetToolTip(sharedServiceHosts, Loc.T("Služby se stejným nenulovým PID hlášeným správcem služeb. Kombinuje se s filtrem stavu a hledáním."));
        controls.Children.Add(sharedServiceHosts);
        toolbar.Children.Add(new ScrollViewer { Content = controls, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        serviceCount.HorizontalAlignment = HorizontalAlignment.Right; serviceCount.VerticalAlignment = VerticalAlignment.Center;
        var serviceCommands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
        serviceCommands.Children.Add(serviceCount); serviceCommands.Children.Add(serviceActionsButton);
        Grid.SetColumn(serviceCommands, 1); toolbar.Children.Add(serviceCommands); inventory.Children.Add(toolbar);
        var table = new Grid { MinWidth = 706 }; table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) }); table.RowDefinitions.Add(new RowDefinition());
        var columns = new Grid { Padding = new Thickness(18, 0, 18, 0), Background = Display.Brush(0x1d252a) };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(105), new GridLength(140), new GridLength(80), new GridLength(150) }) columns.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        columns.ColumnDefinitions[0].MinWidth = 210;
        string[] headings = [Loc.T("Služba"), Loc.T("Stav"), Loc.T("Spouštění"), "PID", Loc.T("Účet")];
        for (int i = 0; i < headings.Length; ++i) {
            int column = i; var button = Button(headings[i]); button.BorderThickness = new Thickness(0); button.Padding = new Thickness(0); button.FontSize = 11;
            button.HorizontalContentAlignment = i == 3 ? HorizontalAlignment.Right : HorizontalAlignment.Left; button.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (i == 3) button.Margin = new Thickness(0, 0, 15, 0);
            button.Click += (_, _) => UpdateServices(() => servicesModel!.Sort(column)); Grid.SetColumn(button, i); columns.Children.Add(button);
        }
        table.Children.Add(columns);
        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.HeightProperty, ServiceRowHeight));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, ServiceRowHeight));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); serviceList.ItemContainerStyle = style;
        serviceList.ItemTemplate = serviceHostTemplates["ServiceHostTemplate"].As<DataTemplate>();
        serviceList.ContainerContentChanging += (_, args) => {
            if (!args.InRecycleQueue && args.Item is ServiceRow row) AutomationProperties.SetName(args.ItemContainer, row.AccessibleName);
        };
        serviceList.SelectionChanged += (_, _) => {
            if (updatingServices || servicesModel is null) return;
            if (serviceList.SelectedItem is ServiceRow row) servicesModel.Select(row.Name);
            RefreshServiceDetail();
            RefreshServiceActions();
        };
        AutomationProperties.SetName(serviceList, Loc.T("Systémové služby"));
        AutomationProperties.SetAutomationId(serviceList, "services-list");
        Grid.SetRow(serviceList, 1); table.Children.Add(serviceList);
        serviceEmpty.HorizontalAlignment = HorizontalAlignment.Center; serviceEmpty.VerticalAlignment = VerticalAlignment.Center; Grid.SetRow(serviceEmpty, 1); table.Children.Add(serviceEmpty);
        var scroll = new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        scroll.SizeChanged += (_, args) => table.Width = Math.Max(706, args.NewSize.Width);
        Grid.SetRow(scroll, 1); inventory.Children.Add(scroll); serviceWorkspace.Children.Add(inventory);
        BuildServiceDetail(); Grid.SetColumn(serviceDetailScroll, 1); serviceWorkspace.Children.Add(serviceDetailScroll);
        var body = Card(serviceWorkspace); Grid.SetRow(body, 1); servicesPage.Children.Add(body);
        servicesPage.Visibility = Visibility.Collapsed; page.Children.Add(servicesPage);
    }

    private void UpdateServices(Action update)
    {
        updatingServices = true;
        try { update(); } finally { updatingServices = false; }
        RefreshServices();
    }
    /// <summary>Shows a pin or note that changed: the order, the row's tag and accessible name, and the search by note.</summary>
    private void ServiceNoteChanged(string name)
    {
        if (servicesModel is null) return;
        UpdateServices(() => servicesModel.Annotate(name));
        if (servicesModel.Find(name) is not { } row) return;
        // A row that moved gets its name with its new container; one that stayed is named here.
        if (serviceList.ContainerFromItem(row) is { } container) AutomationProperties.SetName(container, row.AccessibleName);
        if (view == DesktopView.Services && ReferenceEquals(servicesModel.Selected, row)) FocusViewList(false);
    }
    private void TickServices(bool active)
    {
        if (servicesModel is null) return;
        // Spojení a porty names the services of a host, so it lets them load once even while the values are paused.
        servicesModel.SetActivity(active, model.Paused && (view != DesktopView.Connections || servicesModel.Time != 0));
        if (!active) return;
        // Spojení a porty only asks which services a process hosts; the list of this view is not on screen then.
        if (view != DesktopView.Services) {
            updatingServices = true;
            // The services only name the rows of shared hosts there; a failed read must not stop the connections.
            try { servicesModel.Tick(); } catch (NativeMonitorException) { } finally { updatingServices = false; }
            return;
        }
        var restoreScroll = PreserveServiceScroll();
        updatingServices = true; bool changed;
        long tickBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        try { changed = servicesModel.Tick(); } finally { updatingServices = false; }
        PerfLog.Instance?.Source("services.tick", tickBegan);
        if (changed || secondTick) { RefreshServices(); restoreScroll(); }
    }
    private void RefreshServices()
    {
        if (servicesModel is null) return;
        if (pendingServicePid != 0 && servicesModel.Time != 0) {
            if (ServiceJump.Pick(servicesModel.Visible.Select(row => (row.Name, row.Pid)), pendingServicePid) is { } first) servicesModel.Select(first);
            pendingServicePid = 0;
        }
        updatingServices = true;
        try { serviceList.SelectedItem = servicesModel.Selected; sharedServiceHosts.IsChecked = servicesModel.SharedHostsOnly; } finally { updatingServices = false; }
        serviceCount.Text = ServiceText.Count(servicesModel.Visible.Count);
        sharedServiceHosts.Content = Loc.F("Společný PID ({0})", servicesModel.SharedHostCount);
        serviceEmpty.Visibility = servicesModel.Visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(serviceEmpty, servicesModel.Error.Length > 0 ? servicesModel.Error : null);
        serviceEmpty.Text = servicesModel.Error.Length > 0 ? ServicesFailed() : servicesModel.Time == 0 ? Loc.T("Načítám služby…") : Loc.T("Žádná služba neodpovídá filtru.");
        var counts = new[] { servicesModel.All.Count, servicesModel.All.Count(row => row.State == 4), servicesModel.All.Count(row => row.State == 1), servicesModel.All.Count(row => row.State != 1 && row.State != 4) };
        for (int i = 0; i < serviceCounters.Count; ++i) {
            serviceCounters[i].Text = servicesModel.Time == 0 ? "—" : counts[i].ToString();
            serviceCounters[i].Foreground = Display.Brush(i == (int)servicesModel.Filter ? 0xedc08bu : 0xe9eef0u);
            serviceFilters[i].Background = Display.Brush(i == (int)servicesModel.Filter ? 0x28343bu : 0x1d252au);
        }
        RefreshServiceDetail();
        RefreshServiceActions();
    }
    private Action PreserveServiceScroll()
    {
        var source = servicesModel!;
        var scroll = Descendant<ScrollViewer>(serviceList);
        double offset = scroll?.VerticalOffset ?? 0;
        int index = (int)(offset / ServiceRowHeight);
        var anchor = index < source.Visible.Count ? source.Visible[index] : null;
        double remainder = offset % ServiceRowHeight;
        return () => {
            if (scroll is null || anchor is null) return;
            int current = source.Visible.IndexOf(anchor);
            double target = current >= 0 ? current * ServiceRowHeight + remainder : offset;
            if (Math.Abs(target - scroll.VerticalOffset) < 0.5) return;
            serviceList.UpdateLayout(); scroll.ChangeView(null, target, null, true);
        };
    }
    private void ResizeServices()
    {
        bool stacked = root.ActualWidth <= 1100;
        // Stacked, the list keeps two thirds; with nothing selected the list gets the whole page (the hint adds nothing there).
        bool selected = servicesModel?.Selected is not null;
        serviceDetailScroll.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        var detailWidth = new GridLength(stacked || !selected ? 0 : 330);
        if (serviceWorkspace.ColumnDefinitions[1].Width != detailWidth) serviceWorkspace.ColumnDefinitions[1].Width = detailWidth;
        var detailHeight = stacked && selected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        var listHeight = new GridLength(stacked ? 2 : 1, GridUnitType.Star);
        if (serviceWorkspace.RowDefinitions[1].Height != detailHeight) serviceWorkspace.RowDefinitions[1].Height = detailHeight;
        if (serviceWorkspace.RowDefinitions[0].Height != listHeight) serviceWorkspace.RowDefinitions[0].Height = listHeight;
        Grid.SetColumn(serviceDetailScroll, stacked ? 0 : 1); Grid.SetRow(serviceDetailScroll, stacked ? 1 : 0);
        serviceDetailScroll.BorderThickness = stacked ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
    }
    private string ServicesFooter()
    {
        if (servicesModel is null) return Loc.T("Načítám služby…");
        return TableState.ServiceFooter(model.Paused ? Loc.T("Pozastaveno") : servicesModel.Stale ? Loc.T("Zastaralá data") : Loc.T("Živá data"),
                servicesModel.Query.Length > 0 ? servicesModel.Visible.Count : null, servicesModel.All.Count,
                servicesModel.Time == 0 ? "—" : Display.Number((NativeMonitor.MonotonicNowNs - servicesModel.Time) / 1_000_000_000d, " s"))
            + (servicesModel.Error.Length == 0 ? "" : " · " + ServicesFailed());
    }

    /// <summary>What a failed read of the services means for the user; the text of the failure itself goes to a tooltip.</summary>
    private string ServicesFailed() => model.Paused ? Loc.T("Služby se nepodařilo načíst") : Loc.T("Služby se nepodařilo načíst, zkouší se to znovu");
}
