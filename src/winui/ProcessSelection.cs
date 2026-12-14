using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly ProcessSlots processSlots = [];
    private readonly Dictionary<ProcessRow, ProcessSlot> slotsByRow = [];
    private bool updatingProcessSlots;
    private double slotsAssignMs, slotsRestoreMs, slotsFocusMs;
    private ProcessRow? SelectedProcess => (processList.SelectedItem as ProcessSlot)?.Row;

    private void ToggleProcessBranch(ProcessRow row)
    {
        if (model.Mode is ProcessMode.Tree or ProcessMode.Applications && row.HasChildren && model.IsCurrent(row)) model.Toggle(row);
    }

    /// <summary>
    /// Opens Procesy and selects the row; a parked selection from the last visit must not replace it. The filters stay as the
    /// user left them and are loosened (see <see cref="ProcessReveal"/>) only while the row is not listed.
    /// </summary>
    private void RevealProcess(ProcessRow row)
    {
        CancelNavigationRestore();
        ShowView(DesktopView.Processes);
        CancelNavigationRestore();
        bool system = model.HideSystem && ProcessVisibility.IsSystem(row);
        bool loosened = ProcessReveal.Walk(() => model.VisibleProcesses.Contains(row), system, processQuery.Length > 0, model.Mode, step => {
            if (step == RevealStep.ShowSystem) model.SetHideSystem(false);
            else if (step == RevealStep.ClearSearch) { processQuery = ""; model.SetQuery(""); SetNavigationSearchText(""); }
            else model.SetMode(ProcessMode.All);
        }).Count > 0;
        if (loosened) RefreshProcesses();
        pendingReveal = row;
        // A list shown for the first time drops a selection made before it loads, so it selects once loaded.
        if (processList.IsLoaded) ApplyPendingReveal();
        else processList.Loaded += RevealOnLoaded;
    }

    private void RevealOnLoaded(object sender, RoutedEventArgs args)
    {
        processList.Loaded -= RevealOnLoaded;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyPendingReveal);
    }

    private void ApplyPendingReveal()
    {
        if (pendingReveal is not { } row || view != DesktopView.Processes || !slotsByRow.ContainsKey(row)) return;
        pendingReveal = null;
        SelectProcess(row);
        FocusViewList(false, FocusState.Programmatic);
    }

    private ProcessRow? pendingReveal;

    private void SelectProcess(ProcessRow row, bool scroll = true)
    {
        processList.SelectedItems.Clear();
        if (!slotsByRow.TryGetValue(row, out var slot)) return;
        processList.SelectedItem = slot;
        if (scroll) processList.ScrollIntoView(slot, ScrollIntoViewAlignment.Leading);
    }

    private Action PreserveProcessView(MonitorModel source)
    {
        ProcessRow[] selected = [];
        ProcessRow? anchor = null, focused = null, primary = null;
        double remainder = 0;
        ScrollViewer? scroll = null;
        bool bound = false;
        void Replacing()
        {
            bound = ReferenceEquals(processList.ItemsSource, processSlots);
            if (!bound) return;
            selected = processList.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row).ToArray();
            primary = SelectedProcess;
            scroll ??= Descendant<ScrollViewer>(processList);
            int index = (int)((scroll?.VerticalOffset ?? 0) / ProcessTable.RowHeight);
            anchor = index > 0 && index < source.VisibleProcesses.Count ? source.VisibleProcesses[index] : null;
            remainder = (scroll?.VerticalOffset ?? 0) % ProcessTable.RowHeight;
            DependencyObject? focus = null;
            // A pointer event can still rebuild the rows while the window closes; its XamlRoot is gone by then and the focus query throws.
            try { focus = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject; } catch (ArgumentException) { }
            while (focus is not null && focus is not ListViewItem) focus = VisualTreeHelper.GetParent(focus);
            focused = ((focus as ListViewItem)?.Content as ProcessSlot)?.Row;
            updatingProcessSlots = true;
        }
        void Replaced()
        {
            if (!bound) return;
            long began = Stopwatch.GetTimestamp();
            processList.SelectedItems.Clear();
            processSlots.BeginBulk(source.VisibleProcesses.Count);
            processSlots.TrimTo(source.VisibleProcesses.Count);
            slotsByRow.Clear();
            for (int i = 0; i < source.VisibleProcesses.Count; ++i) {
                var row = source.VisibleProcesses[i];
                if (i == processSlots.Count) processSlots.Append(row, value => new ProcessSlot(value) { Columns = processTable.Columns, ToggleBranch = ToggleProcessBranch });
                else processSlots[i].Assign(row);
                slotsByRow.Add(row, processSlots[i]);
            }
            processSlots.EndBulk();
            long assigned = Stopwatch.GetTimestamp();
            if (primary is not null && slotsByRow.TryGetValue(primary, out var main)) processList.SelectedItems.Add(main);
            foreach (var row in selected) if (row != primary && slotsByRow.TryGetValue(row, out var slot)) processList.SelectedItems.Add(slot);
            if (anchor is not null) {
                int index = source.VisibleProcesses.IndexOf(anchor);
                if (index >= 0) scroll?.ChangeView(null, index * ProcessTable.RowHeight + remainder, null, true);
            }
            long restored = Stopwatch.GetTimestamp();
            if (focused is not null && source.VisibleProcesses.Contains(focused)) {
                processList.UpdateLayout();
                (processList.ContainerFromItem(slotsByRow[focused]) as ListViewItem)?.Focus(FocusState.Keyboard);
            }
            slotsAssignMs = Stopwatch.GetElapsedTime(began, assigned).TotalMilliseconds;
            slotsRestoreMs = Stopwatch.GetElapsedTime(assigned, restored).TotalMilliseconds;
            slotsFocusMs = Stopwatch.GetElapsedTime(restored).TotalMilliseconds;
            updatingProcessSlots = false;
            if (pendingReveal is not null && processList.IsLoaded) ApplyPendingReveal();
            RefreshSelection();
        }
        source.VisibleProcesses.Replacing += Replacing;
        source.VisibleProcesses.Replaced += Replaced;
        return () => {
            source.VisibleProcesses.Replacing -= Replacing;
            source.VisibleProcesses.Replaced -= Replaced;
        };
    }

    private static T? Descendant<T>(DependencyObject element) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); ++i) {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is T found) return found;
            if (Descendant<T>(child) is { } descendant) return descendant;
        }
        return null;
    }
}
