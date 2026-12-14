using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public static partial class WinUiChecks
{
    internal static unsafe void ContextMenus()
    {
        NetworkFilters();
        using var model = new MonitorModel();
        model.SetPaused(true);
        ApplyProcesses(model, Process(62001, 100, 1), Process(62002, 200, 2));
        var a = model.Processes.Single(row => row.Key.Pid == 62001);
        var b = model.Processes.Single(row => row.Key.Pid == 62002);
        var first = new ProcessSlot(a); var second = new ProcessSlot(b);
        var list = new ListView { SelectionMode = ListViewSelectionMode.Extended };
        list.Items.Add(first); list.Items.Add(second); list.SelectedItem = first;
        Require(ReferenceEquals(ContextListSelection.Select(list, second), second) && list.SelectedItems.Count == 1
            && ReferenceEquals(list.SelectedItem, second), "A context request retained the previous row instead of selecting the clicked row.");
        list.SelectedItems.Add(first);
        var selected = list.SelectedItems.ToArray();
        ContextListSelection.Select(list, second);
        Require(list.SelectedItems.Count == 2 && selected.All(list.SelectedItems.Contains), "A context request on a selected row discarded the multiselection.");
        Require(ContextListSelection.FromSource(list, list, keyboard: false) is null && list.SelectedItems.Count == 2,
            "An empty pointer request targeted an old selected row.");
        Require(ReferenceEquals(ContextListSelection.FromSource(list, list, keyboard: true), list.SelectedItem)
            && list.SelectedItems.Count == 2, "A keyboard context request discarded the focused list's current selection.");
        Require(ContextListSelection.Select(list, new ProcessSlot(a)) is null && list.SelectedItems.Count == 2,
            "A foreign row became the context selection.");
        var resources = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var cpu = new ResourceRow("context-cpu", ResourceKind.Cpu); var memory = new ResourceRow("context-memory", ResourceKind.Memory);
        resources.Items.Add(cpu); resources.Items.Add(memory); resources.SelectedItem = cpu;
        ResourceRow? selectedResource = cpu; int resourceSelectionChanges = 0;
        resources.SelectionChanged += (_, _) => { selectedResource = resources.SelectedItem as ResourceRow; ++resourceSelectionChanges; };
        Require(ReferenceEquals(ContextListSelection.Select(resources, memory), memory)
            && ReferenceEquals(resources.SelectedItem, memory) && ReferenceEquals(selectedResource, memory) && resourceSelectionChanges == 1,
            "A single-selection resource context did not select the unselected clicked row.");
        Require(ReferenceEquals(ContextListSelection.Select(resources, memory), memory)
            && ReferenceEquals(ContextListSelection.FromSource(resources, resources, keyboard: true), memory) && resourceSelectionChanges == 1,
            "An existing resource selection or keyboard context lost its selected row.");
        Require(ContextListSelection.FromSource(resources, resources, keyboard: false) is null
            && ContextListSelection.Select(resources, new ResourceRow("foreign", ResourceKind.Memory)) is null
            && ReferenceEquals(resources.SelectedItem, memory) && resourceSelectionChanges == 1,
            "An empty or foreign resource pointer request changed the previous selection.");
        var snapshot = new ProcessContextSnapshot(list);
        Require(snapshot.Matches(model, list), "A current context selection failed its identity guard.");
        second.Assign(a);
        Require(!snapshot.Matches(model, list), "A recycled process slot retained a menu for another row.");
        second.Assign(b); list.SelectedItems.Remove(first);
        Require(!snapshot.Matches(model, list), "A changed multiselection retained the previous context targets.");
        list.SelectedItems.Add(first);
        var current = new ProcessContextSnapshot(list);
        ApplyProcesses(model, Process(62001, 101, 1), Process(62002, 200, 2));
        Require(!current.Matches(model, list), "A PID reused for another process lifetime retained a context action.");
        var solo = new ListView { SelectionMode = ListViewSelectionMode.Extended };
        var live = model.Processes.Single(row => row.Key.Pid == 62002);
        var slot = new ProcessSlot(live); solo.Items.Add(slot); solo.SelectedItem = slot;
        var creation = new ProcessContextSnapshot(solo);
        live.SetCreatedTime(live.Created100ns + 1);
        Require(!creation.Matches(model, solo), "A changed raw creation time retained a previous context action.");
        var service = new ServiceRow("fixture-context-service");
        service.Update(new ServiceInfo { State = 1, Config = new ServiceConfigInfo { Error = 5 } });
        var serviceList = new ListView { SelectionMode = ListViewSelectionMode.Single };
        serviceList.Items.Add(service); serviceList.SelectedItem = service;
        var serviceSnapshot = new ServiceContextSnapshot(service);
        Require(serviceSnapshot.Matches(service, serviceList), "The unchanged service context did not retain its row identity.");
        Require(!serviceSnapshot.Matches(new ServiceRow(service.Name), serviceList), "Another service row with the same name retained an old context action.");
        service.Update(new ServiceInfo { State = 4, Config = new ServiceConfigInfo { Error = 5 } });
        Require(!serviceSnapshot.Matches(service, serviceList), "A service state change retained an old context action.");
        App.Trace("Context selection guards passed: clicked row, multiselect, empty/keyboard list requests, recycled slots, PID reuse, raw creation time and service identity/state; no action invoked");
    }
}

public sealed partial class MainWindow
{
    internal async Task CheckResourceContextMenuAsync()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(view == DesktopView.Performance && resourceList.XamlRoot is not null
            && resourceList.SelectionMode == ListViewSelectionMode.Single, "Resource context QA requires the live single-selection performance list.");
        var previous = resourceList.SelectedItem as ResourceRow;
        var target = model.Resources.FirstOrDefault(row => !ReferenceEquals(row, previous))
            ?? throw new InvalidOperationException("Resource context QA requires an unselected resource row.");
        MenuFlyout? menu = null;
        try {
            resourceList.ScrollIntoView(target); resourceList.UpdateLayout();
            var container = resourceList.ContainerFromItem(target) as ListViewItem
                ?? throw new InvalidOperationException("Resource context QA could not realize the clicked row.");
            Require(ReferenceEquals(ContextListSelection.FromSource(resourceList, container, keyboard: false), target)
                && ReferenceEquals(selectedResource, target) && ResourceContextCurrent(target),
                "A pointer context request did not select its unselected resource before menu construction.");
            menu = PerformanceContextMenu(target); AddNetworkItems(menu.Items);
            activeContextMenu?.Hide(); activeContextMenu = menu;
            menu.ShowAt(container);
            await Task.Delay(100);
            Require(menu.IsOpen && ResourceContextCurrent(target), "The clicked resource context menu failed to open or lost its target.");
            LayoutAudit.SmokeAbove("menu/resource-context", root, []);
            App.Trace("Live resource context passed: unselected single-list row, current resource and open performance/network menu; no action invoked");
        } finally {
            menu?.Hide(); if (ReferenceEquals(activeContextMenu, menu)) activeContextMenu = null;
            resourceList.SelectedItem = NetworkResourceFilter.SelectionAfterFilter(model.Resources, previous);
            RefreshPerformance();
        }
    }

    // Toggles both live network filters through the real menu items and restores the user's choice.
    internal void CheckLiveNetworkFilters()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var original = model.NetworkFilters;
        var network = model.AllResources.Where(row => row.Kind == ResourceKind.Network).ToArray();
        string Names(IEnumerable<ResourceRow> rows) => string.Join(", ", rows.Select(row => row.Description.Length > 0 ? row.Description : row.Title));
        void Expect(NetworkFilterOptions options)
        {
            Require(model.NetworkFilters == options, $"The network menu set {model.NetworkFilters} instead of {options}.");
            var expected = network.Where(row => NetworkResourceFilter.Includes(row, options)).ToHashSet();
            var shown = model.Resources.Where(row => row.Kind == ResourceKind.Network).ToHashSet();
            Require(shown.SetEquals(expected), $"Visible network rows differ from the filter {options}: {Names(shown)}.");
            Require(resourceList.SelectedItem is ResourceRow selected && model.Resources.Contains(selected), "Network filtering left a hidden or empty selection.");
        }
        void Toggle(string id)
        {
            var menu = new MenuFlyout(); AddNetworkItems(menu.Items);
            var item = menu.Items.OfType<ToggleMenuFlyoutItem>().Single(item => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(item) == id);
            new Microsoft.UI.Xaml.Automation.Peers.ToggleMenuFlyoutItemAutomationPeer(item).Toggle();
        }
        try {
            if (original != default) ChangeNetworkFilters(default);
            Expect(default);
            Require(model.Resources.Where(row => row.Kind == ResourceKind.Network).All(row => row.IsNetworkConnected && !row.IsVirtualNetwork),
                "The default network view showed a disconnected or auxiliary interface.");
            Require(network.Where(row => row.IsNetworkConnected && row.HardwareFacts.TryGetValue("Druh rozhraní", out var type) && type is "VPN" or "PPP")
                .All(model.Resources.Contains), "A connected VPN or PPP interface was hidden by default.");
            App.Trace("Live network default: " + Names(model.Resources.Where(row => row.Kind == ResourceKind.Network)));
            Toggle("context-network-auxiliary"); Expect(new(false, true));
            Toggle("context-network-disconnected"); Expect(new(true, true));
            Require(model.Resources.Count(row => row.Kind == ResourceKind.Network) == network.Length, "Both network options hid an inventory row.");
            Toggle("context-network-auxiliary"); Expect(new(true, false));
            Toggle("context-network-disconnected"); Expect(default);
            Require(NetworkViewPreference.Read() == default, "The last network menu choice was not saved.");
            App.Trace($"Live network filters passed: {network.Length} interfaces, hidden by default: " + Names(network.Where(row => !model.Resources.Contains(row))));
        } finally {
            ChangeNetworkFilters(original);
        }
    }
}
