using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;
using Windows.System;

namespace NksTaskMgr.WinUI;

public sealed partial class MonitorModel
{
    private DeviceList<ResourceRow>? devices;

    /// <summary>
    /// The tiles of the Performance list: <see cref="Resources"/> without the devices the user hid, in the user's order.
    /// Hidden devices stay in <see cref="Resources"/> and keep their history.
    /// </summary>
    public ObservableCollection<ResourceRow> ShownResources { get; } = [];
    /// <summary>What the user hid and reordered in <see cref="ShownResources"/>.</summary>
    internal DeviceList<ResourceRow> Devices => devices ??= new(ShownResources);

    private static string? DiskCapacity(ResourceRow row) =>
        row.Kind == ResourceKind.Disk && row.HardwareFacts.TryGetValue("Kapacita disku", out var capacity) ? capacity : null;

    /// <summary>Takes the saved layout and names the connected devices against it.</summary>
    internal void RestoreDevices(string? hidden, string? order) { Devices.Layout.Restore(hidden, order); SyncShownResources(); }

    // Runs when the device set, a device name or the network filter changed, never on a plain refresh.
    private void SyncShownResources()
    {
        var rows = resources.Values.OrderBy(row => row.Kind == ResourceKind.Cpu ? 0 : row.Kind == ResourceKind.Memory ? 1 : 2).ToArray();
        var names = new (ResourceKind, string)[rows.Length];
        var listed = new bool[rows.Length];
        for (int i = 0; i < rows.Length; ++i) {
            names[i] = (rows[i].Kind, Devices.Layout.Resolve(rows[i].Kind, rows[i].Description, DiskCapacity(rows[i])));
            listed[i] = NetworkResourceFilter.Includes(rows[i], NetworkFilters);
        }
        Devices.Update(rows, DeviceLayout.Keys(names), listed);
    }
}

public sealed partial class MainWindow
{
    private ResourceRow? listedSelection;
    private int shownDeviceCount = -1, hiddenDeviceCount = -1, filteredDeviceCount = -1;

    /// <summary>
    /// Lets the user hide and reorder the tiles of the device list: from the tile menu, with Alt+Up and Alt+Down, and by
    /// dragging, which the list does itself by moving the row in the collection it is bound to.
    /// </summary>
    private void ConfigureDeviceList()
    {
        resourceList.CanDragItems = resourceList.CanReorderItems = resourceList.AllowDrop = true;
        resourceList.PreviewKeyDown += (_, args) => {
            if (args.Handled || args.Key is not (VirtualKey.Up or VirtualKey.Down) || !ShortcutModifier(VirtualKey.Menu)
                || ShortcutModifier(VirtualKey.Control) || ShortcutModifier(VirtualKey.Shift)) return;
            args.Handled = true;
            var container = ContextAncestor<ListViewItem>(args.OriginalSource as DependencyObject, resourceList);
            if (((container is null ? null : resourceList.ItemFromContainer(container) as ResourceRow) ?? selectedResource) is not { } row) return;
            int step = args.Key == VirtualKey.Up ? -1 : 1;
            ChangeDeviceList(() => model.Devices.Move(row, step));
            resourceList.ScrollIntoView(row);
        };
        resourceList.SelectionChanged += (_, _) => { if (resourceList.SelectedItem is ResourceRow row) listedSelection = row; };
        model.ShownResources.CollectionChanged += (_, args) => {
            // The list takes a dragged tile out and adds it at the drop place; a tile the model adds arrives inside its own update.
            if (model.Devices.Syncing || args.Action != NotifyCollectionChangedAction.Add || args.NewItems is not { Count: 1 } items
                || items[0] is not ResourceRow row) return;
            bool selected = ReferenceEquals(listedSelection, row);
            model.Devices.Adopt(row);
            // The list is still inside its own change here, and it may have dropped the selection of the tile it moved.
            DispatcherQueue.TryEnqueue(() => {
                model.Devices.Refresh();
                if (selected && model.ShownResources.Contains(row) && !ReferenceEquals(resourceList.SelectedItem, row)) resourceList.SelectedItem = row;
            });
        };
    }

    /// <summary>
    /// The tile to select when none is: the one selected last while it is listed, because the list drops the selection of a
    /// tile that changes places, otherwise the first one.
    /// </summary>
    private ResourceRow? DeviceToSelect() => listedSelection is not null && model.ShownResources.Contains(listedSelection)
        ? listedSelection : model.ShownResources.FirstOrDefault();

    private ResourceRow? defaultDevice;
    private long defaultDeviceUntil;

    /// <summary>
    /// Selects a device when none is. At a start the devices arrive one after another, on a busy computer a disk before the processor,
    /// so the first tile stays selected while they do; a device that the user or the saved session selects ends it.
    /// </summary>
    private void FollowDefaultDevice(long nowMs)
    {
        var shown = model.ShownResources;
        if (selectedResource is null || !shown.Contains(selectedResource)) {
            var device = DeviceToSelect();
            if (listedSelection is null && device is not null) { defaultDevice = device; defaultDeviceUntil = nowMs + 10_000; }
            resourceList.SelectedItem = device;
        } else if (defaultDevice is not null) {
            if (!ReferenceEquals(selectedResource, defaultDevice) || nowMs > defaultDeviceUntil) defaultDevice = null;
            else if (!ReferenceEquals(shown[0], defaultDevice)) resourceList.SelectedItem = defaultDevice = shown[0];
        }
    }

    /// <summary>
    /// Runs a change of the device list and keeps a device selected: the same one while it is listed, otherwise
    /// <paramref name="successor"/> or the first tile.
    /// </summary>
    private void ChangeDeviceList(Action change, ResourceRow? successor = null)
    {
        if (view != DesktopView.Performance) return;
        var selected = selectedResource;
        change();
        var shown = model.ShownResources;
        var wanted = selected is not null && shown.Contains(selected) ? selected
            : successor is not null && shown.Contains(successor) ? successor : shown.FirstOrDefault();
        if (!ReferenceEquals(resourceList.SelectedItem, wanted)) resourceList.SelectedItem = wanted;
        else RefreshPerformance();
    }

    /// <summary>Hides a tile or lists it again. Hiding the selected device selects the next visible one, after the last tile the previous one.</summary>
    private void SetDeviceHidden(ResourceRow row, bool hidden)
    {
        var shown = model.ShownResources;
        int index = shown.IndexOf(row);
        var successor = !hidden || index < 0 ? null : index + 1 < shown.Count ? shown[index + 1] : index > 0 ? shown[index - 1] : null;
        bool changed = false;
        ChangeDeviceList(() => changed = hidden ? model.Devices.Hide(row) : model.Devices.Show(row), successor);
        if (changed && hidden) Note(Loc.F("Skryto: {0}. Znovu zobrazit lze v nabídce Zobrazená zařízení.", DeviceCaption(row)));
    }

    /// <summary>Selects a device for the Performance view and lists it again when the user had hidden it.</summary>
    private void SelectResource(ResourceRow row)
    {
        model.Devices.Show(row);
        if (model.ShownResources.Contains(row)) resourceList.SelectedItem = row;
    }

    private static string DeviceCaption(ResourceRow row) => row.Title.Length == 0 ? row.Description
        : row.Description.Length == 0 ? row.Title : row.Title + " · " + row.Description;

    /// <summary>
    /// Adds the commands that hide and reorder the tiles of the device list to <paramref name="items"/>, which end up in
    /// <paramref name="menu"/> or in a submenu of it. Without a tile, on the empty part of the list or its header, only the
    /// list of shown devices and the reset are offered.
    /// </summary>
    private void AddDeviceItems(MenuFlyout menu, IList<MenuFlyoutItemBase> items, ResourceRow? tile)
    {
        if (items.Count > 0) items.Add(new MenuFlyoutSeparator());
        var devices = model.Devices;
        // The closing menu returns the focus to the tile it was opened on, and the list may have built that tile anew.
        void Refocus() { if (tile is not null) menu.Closed += (_, _) => { if (view == DesktopView.Performance) FocusViewList(false, FocusState.Programmatic); }; }
        if (tile is not null)
            items.Add(ContextItem(Loc.T("Skrýt zařízení"), "context-resource-hide", devices.CanHide(tile), () => { SetDeviceHidden(tile, true); Refocus(); }));
        var shown = new MenuFlyoutSubItem { Text = Loc.T("Zobrazená zařízení") };
        AutomationProperties.SetAutomationId(shown, "context-resource-shown");
        int number = 0;
        foreach (var row in devices.Listed) {
            bool visible = model.ShownResources.Contains(row);
            var item = new ToggleMenuFlyoutItem { Text = DeviceCaption(row), IsChecked = visible, IsEnabled = !visible || devices.CanHide(row) };
            AutomationProperties.SetAutomationId(item, "context-resource-shown-" + number++);
            item.Click += (_, _) => { SetDeviceHidden(row, !item.IsChecked); Refocus(); };
            shown.Items.Add(item);
        }
        items.Add(shown);
        if (tile is not null) {
            var up = ContextItem(Loc.T("Posunout nahoru"), "context-resource-up", devices.CanMove(tile, -1), () => ChangeDeviceList(() => devices.Move(tile, -1)));
            var down = ContextItem(Loc.T("Posunout dolů"), "context-resource-down", devices.CanMove(tile, 1), () => ChangeDeviceList(() => devices.Move(tile, 1)));
            up.KeyboardAcceleratorTextOverride = "Alt+↑"; down.KeyboardAcceleratorTextOverride = "Alt+↓";
            items.Add(up); items.Add(down);
        }
        items.Add(ContextItem(Loc.T("Obnovit výchozí zobrazení a pořadí"), "context-resource-reset", !devices.Layout.IsDefault,
            () => { ChangeDeviceList(() => devices.Reset()); Refocus(); }));
    }

    /// <summary>The header counts the listed tiles; its tooltip tells how many devices are hidden. Both change only with the counts.</summary>
    private void RefreshDeviceCount()
    {
        int shown = model.ShownResources.Count, hidden = model.Devices.Hidden, filtered = 0;
        foreach (var row in model.AllResources) if (!NetworkResourceFilter.Includes(row, model.NetworkFilters)) ++filtered;
        if (shown == shownDeviceCount && hidden == hiddenDeviceCount && filtered == filteredDeviceCount) return;
        shownDeviceCount = shown; hiddenDeviceCount = hidden; filteredDeviceCount = filtered;
        resourceCount.Text = filtered == 0 ? Loc.F("{0} zařízení", shown) : Loc.F("{0} zařízení · {1} skryto filtrem", shown, filtered);
        string? note = GraphUx.DeviceNote(hidden == 0 ? null : Loc.F("Skrytá zařízení: {0}. Vrátíte je z nabídky pravého tlačítka.", hidden),
            filtered == 0 ? null : Loc.F("Filtr sítě skrývá odpojená nebo pomocná rozhraní: {0}. Zobrazíte je v nabídce pravého tlačítka.", filtered));
        SetToolTip(resourceCount, note);
        AutomationProperties.SetHelpText(resourceCount, note ?? "");
    }
}
