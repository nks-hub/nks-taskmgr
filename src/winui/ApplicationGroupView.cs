using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly Grid applicationWorkspace = new() { ColumnSpacing = 8 };
    private readonly Button applicationInfo = Button(Loc.T("Info"));
    private readonly TextBlock applicationStatus = new() { FontSize = 11, FontFamily = UiTypography.Font, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock applicationFacts = new() { FontSize = 12, FontFamily = UiTypography.Font, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
    private readonly CancellationTokenSource applicationLifetime = new();
    private ProcessKey? autoSelectedApplication;
    private CancellationTokenSource? applicationRequest;
    private bool applicationsClosed, applicationInfoOpen;
    private long nextApplicationRead;
    private ProcessKey? pendingApplicationSelection;
    private ProcessNavigationState? processNavigation, applicationNavigation;
    private ProcessNavigationState? pendingNavigationRestore;
    private EventHandler<object>? navigationRestoreFrame;

    private sealed record ProcessNavigationState(ProcessMode Mode, string Query, int SortColumn, bool Descending,
        ProcessKey[] Collapsed, ProcessKey[] Selection, ProcessKey? Primary, ProcessKey? Application,
        ProcessKey? Anchor, double AnchorTop, double VerticalOffset, double HorizontalOffset);

    private FrameworkElement BuildApplicationWorkspace(FrameworkElement table)
    {
        // The empty first column and the column spacing keep the offset the process table had beside the removed group list.
        applicationWorkspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) }); applicationWorkspace.ColumnDefinitions.Add(new ColumnDefinition());
        applicationWorkspace.Children.Add(table); Grid.SetColumn(table, 1);
        BuildApplicationTable();
        applicationWorkspace.Children.Add(appsPane); Grid.SetColumnSpan(appsPane, 2);
        applicationInfo.Height = applicationInfo.MinHeight = 28; applicationInfo.Width = 32; applicationInfo.FontSize = 14; applicationInfo.Padding = new Thickness(0);
        applicationInfo.Content = "ⓘ";
        var information = new StackPanel { Spacing = 8, MaxWidth = 420 };
        information.Children.Add(applicationStatus); information.Children.Add(applicationFacts);
        var info = new Flyout { Content = new ScrollViewer { Content = information, MaxHeight = 320, Padding = new Thickness(0, 0, 20, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        info.Opening += (_, _) => { applicationInfoOpen = true; applicationFacts.Text = ApplicationFacts(); };
        info.Closed += (_, _) => applicationInfoOpen = false;
        applicationInfo.Flyout = info;
        AutomationProperties.SetName(applicationInfo, Loc.T("Informace o skupině aplikace")); AutomationProperties.SetAutomationId(applicationInfo, "application-info");
        ToolTipService.SetToolTip(applicationInfo, Loc.T("Informace o vybrané skupině a dostupnosti přehledu."));
        Closed += (_, _) => { CancelNavigationRestore(); applicationsClosed = true; applicationRequest?.Cancel(); applicationLifetime.Cancel(); if (applicationRequest is null) applicationLifetime.Dispose(); };
        ApplyApplicationLayout();
        return applicationWorkspace;
    }

    private void SelectProcessMode(ProcessMode mode)
    {
        var parked = pendingNavigationRestore;
        CancelNavigationRestore();
        bool entering = mode == ProcessMode.Applications && model.Mode != mode;
        bool leaving = model.Mode == ProcessMode.Applications && mode != model.Mode;
        if (!entering && !leaving) { model.SetMode(mode); RefreshProcesses(); return; }
        if (entering) {
            processNavigation = parked is { Mode: not ProcessMode.Applications } && NavigationModelMatches(parked)
                ? parked : CaptureProcessNavigation();
            pendingApplicationSelection = applicationNavigation is null ? processNavigation.Primary : null;
        } else {
            applicationNavigation = CaptureProcessNavigation();
            applicationRequest?.Cancel(); pendingApplicationSelection = null;
        }
        var state = entering ? applicationNavigation : processNavigation;
        state ??= new(mode, "", 0, false, [], [], null, null, null, 0, 0, 0);
        state = state with { Mode = mode };
        processQuery = state.Query; SetNavigationSearchText(state.Query);
        model.RestoreProcessNavigation(mode, state.Query, state.SortColumn, state.Descending, state.Application, state.Collapsed);
        processTable.SetSort(model.SortColumn, model.SortDescending);
        RefreshProcesses(); RestoreProcessNavigation(state);
    }

    private void SetNavigationSearchText(string text)
    {
        if (search.Text == text) return;
        navigationSearchText = text; search.Text = text;
    }

    private void ShowApplications(bool visible)
    {
        if (visible) SelectProcessMode(ProcessMode.Applications);
        else if (model.Mode == ProcessMode.Applications) SelectProcessMode(processNavigation?.Mode ?? ProcessMode.All);
    }

    private static bool HasNavigationIdentity(ProcessRow row) => !row.Key.Boot.IsEmpty
        && row.Key.Kind != GenerationKind.Missing && row.Key.Generation != 0;

    private ProcessNavigationState CaptureProcessNavigation()
    {
        var scroll = Descendant<ScrollViewer>(processList);
        var selected = processList.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row)
            .Where(row => model.IsCurrent(row) && HasNavigationIdentity(row)).Select(row => row.Key).ToArray();
        var primary = SelectedProcess is { } row && model.IsCurrent(row) && HasNavigationIdentity(row) ? row.Key : (ProcessKey?)null;
        var anchor = FirstVisibleProcess();
        string query = view is DesktopView.Processes or DesktopView.Applications ? search.Text : processQuery;
        return new(model.Mode, query, model.SortColumn, model.SortDescending, model.NavigationCollapsed, selected, primary,
            model.Mode == ProcessMode.Applications ? model.Applications.Selected?.Key : null,
            anchor?.Row.Key, anchor?.Top ?? 0, scroll?.VerticalOffset ?? 0, processTable.HorizontalScroll.HorizontalOffset);
    }

    private (ProcessRow Row, double Top)? FirstVisibleProcess()
    {
        if (processPage.Visibility != Visibility.Visible || processList.ItemsPanelRoot is not { } panel) return null;
        (ProcessRow Row, double Top)? first = null;
        foreach (var child in panel.Children) {
            if (child is not FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } container
                || processList.ItemFromContainer(container) is not ProcessSlot slot) continue;
            int index = processList.IndexFromContainer(container);
            if (index < 0 || index >= processList.Items.Count || !ReferenceEquals(processList.Items[index], slot)
                || !model.IsCurrent(slot.Row) || !HasNavigationIdentity(slot.Row)) continue;
            var bounds = container.TransformToVisual(processList).TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (!double.IsFinite(bounds.Top) || !double.IsFinite(bounds.Bottom) || bounds.Bottom <= 0
                || bounds.Top >= processList.ActualHeight || bounds.Right <= 0 || bounds.Left >= processList.ActualWidth) continue;
            if (first is null || bounds.Top < first.Value.Top) first = (slot.Row, bounds.Top);
        }
        return first;
    }

    private void CancelNavigationRestore()
    {
        if (navigationRestoreFrame is not null) CompositionTarget.Rendering -= navigationRestoreFrame;
        navigationRestoreFrame = null; pendingNavigationRestore = null;
    }

    private void RestoreProcessNavigation(ProcessNavigationState state)
    {
        CancelNavigationRestore(); pendingNavigationRestore = state;
        ResumeProcessNavigation();
    }

    private bool NavigationModelMatches(ProcessNavigationState state) => model.Mode == state.Mode
        && model.ProcessQuery == state.Query && model.SortColumn == state.SortColumn && model.SortDescending == state.Descending;

    private bool NavigationPageVisible(ProcessNavigationState state) => processPage.Visibility == Visibility.Visible
        && view == (state.Mode == ProcessMode.Applications ? DesktopView.Applications : DesktopView.Processes);

    private void ResumeProcessNavigation()
    {
        if (pendingNavigationRestore is not { } state) return;
        if (applicationsClosed || !NavigationModelMatches(state)) { CancelNavigationRestore(); return; }
        if (!NavigationPageVisible(state)) {
            if (navigationRestoreFrame is not null) CompositionTarget.Rendering -= navigationRestoreFrame;
            navigationRestoreFrame = null; return;
        }
        if (navigationRestoreFrame is not null) return;
        processList.SelectedItems.Clear();
        var current = model.VisibleProcesses.Where(row => model.IsCurrent(row) && HasNavigationIdentity(row)).ToDictionary(row => row.Key);
        if (state.Primary is { } primary && current.TryGetValue(primary, out var selected)) SelectProcess(selected, false);
        foreach (var key in state.Selection) if (key != state.Primary && current.TryGetValue(key, out var row)
            && slotsByRow.TryGetValue(row, out var slot)) processList.SelectedItems.Add(slot);
        RefreshAppTable();
        var restoredPrimary = SelectedProcess?.Key;
        var restoredSelection = processList.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row.Key).ToHashSet();
        var restoredCollapsed = model.NavigationCollapsed.ToHashSet();
        int frames = 0, settled = 0;
        void Frame(object? sender, object args)
        {
            if (applicationsClosed || !NavigationModelMatches(state) || SelectedProcess?.Key != restoredPrimary
                || !restoredSelection.SetEquals(processList.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row.Key))
                || !restoredCollapsed.SetEquals(model.NavigationCollapsed)) { CancelNavigationRestore(); return; }
            if (!NavigationPageVisible(state)) {
                CompositionTarget.Rendering -= navigationRestoreFrame; navigationRestoreFrame = null; return;
            }
            if (++frames > 8) { CancelNavigationRestore(); return; }
            if (Descendant<ScrollViewer>(processList) is not { } scroll) return;
            var horizontal = processTable.HorizontalScroll;
            double horizontalOffset = Math.Min(state.HorizontalOffset, horizontal.ScrollableWidth);
            bool aligned = false;
            if (state.Anchor is { } key && current.TryGetValue(key, out var row) && model.IsCurrent(row) && slotsByRow.TryGetValue(row, out var slot)) {
                if (frames == 1) { processList.ScrollIntoView(slot, ScrollIntoViewAlignment.Leading); processList.UpdateLayout(); }
                if (processList.ContainerFromItem(slot) is FrameworkElement { IsLoaded: true, ActualHeight: > 0 } container
                    && ReferenceEquals(processList.ItemFromContainer(container), slot)) {
                    double top = container.TransformToVisual(processList).TransformPoint(default).Y;
                    double offset = Math.Clamp(scroll.VerticalOffset + top - state.AnchorTop, 0, scroll.ScrollableHeight);
                    aligned = Math.Abs(top - state.AnchorTop) < .5;
                    if (!aligned) scroll.ChangeView(null, offset, null, true);
                }
            } else {
                double offset = Math.Min(state.VerticalOffset, scroll.ScrollableHeight);
                aligned = Math.Abs(scroll.VerticalOffset - offset) < .5;
                if (!aligned) scroll.ChangeView(null, offset, null, true);
            }
            if (Math.Abs(horizontal.HorizontalOffset - horizontalOffset) >= .5) { horizontal.ChangeView(horizontalOffset, null, null, true); aligned = false; }
            settled = aligned ? settled + 1 : 0;
            if (settled == 2) CancelNavigationRestore();
        }
        navigationRestoreFrame = Frame; CompositionTarget.Rendering += Frame;
    }

    private void RefreshApplications()
    {
        if (model.Mode != ProcessMode.Applications) { ApplyApplicationLayout(); return; }
        applicationStatus.Text = !model.Applications.HasInventory ? model.Applications.Error.Length > 0 ? Loc.T("Přehled není dostupný") : Loc.T("Načítám aplikace…")
            : Loc.F("{0} skupin · ", model.Applications.Visible.Count) + (model.Applications.Stale ? Loc.T("zastaralý přehled")
                : model.Applications.Partial ? Loc.T("částečný přehled") : Loc.T("podle oken"));
        string inventoryDetail = ApplicationInventoryDetail();
        SetToolTip(applicationStatus, inventoryDetail);
        if (model.Held) { model.Applications.RefreshMetrics(true); applicationStatus.Text += Loc.T(" · pořadí a skupiny přidrženy"); }
        // One icon; colour instead of "*" or "!" tells that the inventory is partial, held or unavailable.
        bool warning = model.Applications.Error.Length > 0 || (model.Applications.HasInventory && (model.Applications.Partial || model.Held));
        if (applicationInfo.Content as string != "ⓘ") applicationInfo.Content = "ⓘ";
        applicationInfo.Foreground = Display.Brush(warning ? 0xe0b04au : 0x95a4adu);
        SetToolTip(applicationInfo, applicationStatus.Text +"\n" + inventoryDetail);
        if (applicationInfoOpen) applicationFacts.Text = ApplicationFacts();
        // A group chosen automatically (first start, restored view) gets its root process selected too, once per group.
        if (model.Applications.Selected is { } chosen && chosen.Key != autoSelectedApplication)
            DispatcherQueue.TryEnqueue(() => { if (model.Mode == ProcessMode.Applications && model.Applications.Selected == chosen) SelectApplicationRoot(chosen); });
        ApplyApplicationLayout();
        RefreshAppTable();
    }

    /// <summary>Selects the group's root process so the process commands apply to the chosen application at once.</summary>
    private void SelectApplicationRoot(ApplicationGroupRow group)
    {
        autoSelectedApplication = group.Key;
        if (SelectedProcess is { } current && model.VisibleProcesses.Contains(current)) return;
        var root = model.VisibleProcesses.FirstOrDefault(row => row.Key == group.Key) ?? model.VisibleProcesses.FirstOrDefault();
        if (root is not null) SelectProcess(root, false);
    }

    private void RefreshApplicationInventory()
    {
        if ((view == DesktopView.Applications && model.Mode == ProcessMode.Applications || WindowSearchWanted) && !model.Paused && applicationRequest is null
            && NativeMonitor.MonotonicNowNs >= nextApplicationRead && model.BootIdentity is { State: SampleState.Valid } boot && !boot.Identifier.IsEmpty) {
            var kind = model.Processes.Any(row => row.Key.Kind == GenerationKind.SequenceNumber) ? GenerationKind.SequenceNumber : GenerationKind.CreationTime;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.Token); applicationRequest = cancellation;
            nextApplicationRead = NativeMonitor.MonotonicNowNs + 3_000_000_000;
            _ = ReadApplicationsAsync(boot.Identifier, kind, cancellation);
        }
    }

    private async Task ReadApplicationsAsync(BootIdentifier boot, GenerationKind kind, CancellationTokenSource request)
    {
        long readBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        try {
            var snapshot = await processDetailsClient.ReadApplicationsAsync(boot, kind, request.Token);
            PerfLog.Instance?.Source("apps.read", readBegan);
            if (!applicationsClosed && !request.IsCancellationRequested && (model.Mode == ProcessMode.Applications || WindowSearchWanted) && model.BootIdentity.Identifier == boot) {
                long applyBegan = System.Diagnostics.Stopwatch.GetTimestamp();
                model.ApplyApplications(snapshot);
                PerfLog.Instance?.Source("apps.apply", applyBegan);
                if (pendingApplicationSelection is { } key && model.Applications.Containing(key) is { } group && model.Applications.Visible.Contains(group)) {
                    model.SelectApplication(group.Key);
                    if (model.VisibleProcesses.FirstOrDefault(row => row.Key == key) is { } row) SelectProcess(row, false);
                    pendingApplicationSelection = null;
                }
            }
        } catch (OperationCanceledException) when (request.IsCancellationRequested || applicationsClosed) { }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ObjectDisposedException) {
            if (!applicationsClosed && !request.IsCancellationRequested) model.Applications.Failed(error.Message);
        } finally {
            applicationRequest = null; request.Dispose();
            nextApplicationRead = Math.Max(nextApplicationRead, NativeMonitor.MonotonicNowNs + 3_000_000_000);
            if (applicationsClosed) applicationLifetime.Dispose(); else RefreshProcesses();
        }
    }

    private string ApplicationInventoryDetail() => model.Applications.Error.Length > 0 ? model.Applications.Error
        : model.Applications.Partial ? Loc.T("Některá okna, vazby procesů nebo údaje nemusí být dostupné. ≥ u CPU označuje částečný součet.")
            : Loc.T("Skupiny vycházejí z ověřených vlastníků viditelných oken a jejich potomků.");

    private string ApplicationFacts()
    {
        if (model.Applications.Selected is not { } group) return ApplicationInventoryDetail();
        var first = group.Windows[0];
        var text = new StringBuilder(group.TitleTooltip).Append(" · ").Append(group.Summary)
            .Append(Loc.F("\nKořen PID {0} · {1} · generace {2}", group.Key.Pid, group.Key.Kind, group.Key.Generation));
        if (first.AppIdState == SampleState.Valid) text.Append("\nAUMID: ").Append(first.AppId);
        if (first.PackageState == SampleState.Valid) text.Append(Loc.T(" · balíček: ")).Append(first.Package);
        var hosts = group.Windows.Where(window => window.Host.HasValue).Select(window => window.Host!.Value.Pid).Distinct().ToArray();
        if (hosts.Length > 0) text.Append(Loc.F("\nHostitel pozorovaný v inventáři: PID {0}; sdílený hostitel se nezapočítává více aplikacím.", string.Join(", ", hosts)));
        text.Append(Loc.T("\nCPU je součet dostupných platných hodnot.\n\n")).Append(ApplicationInventoryDetail());
        return text.ToString();
    }

    private void ApplyApplicationLayout()
    {
        bool apps = model.Mode == ProcessMode.Applications;
        // Applications use the single grouped table (F133); the process table stays for the Processes view only.
        SetVisible(applicationWorkspace.Children[0], !apps); SetVisible(appsPane, apps); SetVisible(applicationInfo, apps);
    }

    private static void SetVisible(UIElement element, bool visible)
    {
        var value = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != value) element.Visibility = value;
    }
}
