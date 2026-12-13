using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    /// <summary>What the user sees of the Applications table: sort, selection and the scroll position as the first visible line.</summary>
    private sealed record AppTableState(int SortColumn, bool Descending, string[] Headers, ProcessKey? SelectedGroup, ProcessKey? SelectedProcess,
        string? SelectedLine, string? AnchorLine, double AnchorTop, double VerticalOffset, int Lines);

    /// <summary>Runs <paramref name="body"/> over synthetic rows and application windows and puts the real model, view and navigation state back afterwards.</summary>
    private async Task WithApplicationFixtureAsync(ProcessRow[] rows, ProcessApplicationInfo[] applications, Func<Task> body)
    {
        await NavigationRenderedAsync();
        var originalRows = model.Processes.ToArray();
        var originalState = CaptureProcessNavigation();
        var originalView = view;
        var originalProcesses = processNavigation;
        var originalApplications = applicationNavigation;
        var originalPending = pendingApplicationSelection;
        var originalPendingRestore = pendingNavigationRestore;
        string? originalServiceQuery = servicesModel?.Query;
        double originalIoWidth = processTable.Columns.Items.Single(column => column.Id == 6).Width;
        int originalSortColumn = appSortColumn; bool originalSortDescending = appSortDescending;
        var originalExpanded = expandedApps.ToArray();
        var restoreInventory = model.Applications.PreserveNavigationInventory();
        try {
            processTable.Columns.Resize(6, 500);
            model.ReplayForBenchmark(rows);
            model.ApplyApplications(new ProcessDetailsSnapshot(ProcessDetailsCommand.Applications, ProcessDetailsState.Ok, 0, 0,
                ProcessArchitecture.X64, false, [], [], null, DateTimeOffset.UtcNow) { Applications = applications });
            await body();
        } finally {
            CancelNavigationRestore(); restoreInventory();
            model.ReplayForBenchmark(originalRows);
            model.RestoreProcessNavigation(originalState.Mode, originalState.Query, originalState.SortColumn, originalState.Descending, originalState.Application, originalState.Collapsed);
            processQuery = originalState.Query; SetNavigationSearchText(originalState.Query);
            processTable.Columns.Resize(6, originalIoWidth);
            servicesModel?.SetQuery(originalServiceQuery ?? "");
            processNavigation = originalProcesses; applicationNavigation = originalApplications; pendingApplicationSelection = originalPending;
            appSortColumn = originalSortColumn; appSortDescending = originalSortDescending;
            expandedApps.Clear(); foreach (var key in originalExpanded) expandedApps.Add(key);
            ShowView(originalView); RefreshProcesses(); RestoreProcessNavigation(originalPendingRestore ?? originalState);
            await NavigationRenderedAsync();
        }
    }

    private async Task CheckApplicationNavigationAsync()
    {
        var rows = Enumerable.Range(0, 242).Select(index => NavigationProcess((uint)(900000 + index),
            index is 0 or 121 ? 0u : index < 121 ? 900000u : 900121u, "Navigation " + index.ToString("D3")))
            .Concat(Enumerable.Range(0, 28).Select(index => NavigationProcess((uint)(901000 + index), 0, "Navigation Group " + index.ToString("D2")))).ToArray();
        var applications = new[] { NavigationApplication(rows[0], "Navigation Group Alpha"), NavigationApplication(rows[121], "Navigation Group Beta") }
            .Concat(rows.Skip(242).Select(row => NavigationApplication(row, row.Name))).ToArray();
        await WithApplicationFixtureAsync(rows, applications, async () => {
            ProcessNavigationState? lastProcesses = null, lastApplications = null; AppTableState? lastTable = null;
            // Memory, largest first: Beta outweighs Alpha, the single-process groups follow by their own working sets.
            ProcessKey[] memoryOrder = [rows[121].Key, rows[0].Key, .. rows.Skip(242).Reverse().Select(row => row.Key)];
            foreach (var mode in new[] { ProcessMode.All, ProcessMode.Active, ProcessMode.Tree }) {
                App.Trace("application-navigation start mode " + mode);
                CancelNavigationRestore(); processNavigation = applicationNavigation = null; pendingApplicationSelection = null;
                string text = mode == ProcessMode.Tree ? "" : "Navigation";
                model.RestoreProcessNavigation(mode, text, 3, true, null, []);
                if (mode == ProcessMode.Tree) model.Toggle(rows[121]);
                processQuery = text; ShowView(DesktopView.Processes); RefreshProcesses();
                await SetNavigationQueryAsync(text);
                SelectNavigationRows(rows[5], rows[8], "process view " + mode);
                NavigationRequire(model.VisibleProcesses.Count > 70, "The process table has too few rows to scroll: " + DescribeProcessTable(rows[5], rows[8]));
                await ScrollNavigationAsync(model.VisibleProcesses[70], "process view " + mode, 20);
                var processes = CaptureProcessNavigation();
                NavigationRequire(processes.VerticalOffset > 0 && processes.Anchor is not null && processes.Anchor != processes.Primary,
                    "Process navigation did not capture a distinct visible scroll anchor: " + Describe(processes));

                appSortColumn = 0; appSortDescending = false; expandedApps.Clear();
                new ButtonAutomationPeer(applicationNav).Invoke();
                await NavigationRenderedAsync();
                NavigationRequire(view == DesktopView.Applications && model.Mode == ProcessMode.Applications
                    && processModeButtons.All(item => item.Button.Visibility == Visibility.Collapsed)
                    && appsPane.Visibility == Visibility.Visible && processTable.Visibility == Visibility.Collapsed,
                    $"Application navigation did not use its standalone view: view={view};mode={model.Mode};appsPane={appsPane.Visibility};processTable={processTable.Visibility}");
                await SetNavigationQueryAsync("Navigation Group");
                expandedApps.Add(rows[0].Key); expandedApps.Add(rows[121].Key); RefreshAppTable();
                await SortApplicationTableAsync(3);
                RequireApplicationGroups(memoryOrder, "memory sort " + mode);
                var line = appProcessItems.GetValueOrDefault(rows[150].Key);
                NavigationRequire(line is not null && appItems.Contains(line), "The expanded Beta group does not list its member in the table: " + DescribeAppTable(CaptureAppTable()));
                appsList.SelectedItem = line; RefreshProcesses();
                await NavigationRenderedAsync();
                var lowerLine = appProcessItems.GetValueOrDefault(rows[225].Key);
                NavigationRequire(lowerLine is not null && appItems.Contains(lowerLine), "The expanded Beta group does not list its last members in the table: " + DescribeAppTable(CaptureAppTable()));
                appsList.ScrollIntoView(lowerLine!, ScrollIntoViewAlignment.Leading);
                appsList.UpdateLayout(); await NavigationRenderedAsync();
                var applicationsState = CaptureProcessNavigation();
                var table = CaptureAppTable();
                NavigationRequire(table.SelectedProcess == rows[150].Key && table.SelectedGroup == rows[121].Key && table.SelectedLine == LineId(line!)
                    && table.VerticalOffset > 0 && table.AnchorLine is not null && table.AnchorLine != table.SelectedLine
                    && table.SortColumn == 3 && table.Descending && table.Lines > appItems.Count(item => item.IsGroup) && applicationsState.Primary == rows[150].Key
                    && applicationsState.Primary != processes.Primary,
                    "Application table did not capture its own selection, sort and scroll anchor: " + DescribeAppTable(table) + "; " + Describe(applicationsState));

                new ButtonAutomationPeer(processesNav).Invoke();
                await NavigationRenderedAsync();
                CheckNavigationState(processes, "process return " + mode);
                NavigationRequire(view == DesktopView.Processes && processModeButtons.All(item => item.Button.Visibility == Visibility.Visible)
                    && appsPane.Visibility == Visibility.Collapsed && processTable.Visibility == Visibility.Visible,
                    $"Process navigation retained application-only controls: view={view};appsPane={appsPane.Visibility};processTable={processTable.Visibility}");

                new ButtonAutomationPeer(applicationNav).Invoke();
                await NavigationRenderedAsync();
                CheckNavigationState(applicationsState, "application return " + mode);
                CheckAppTable(table, "application return " + mode);
                new ButtonAutomationPeer(processesNav).Invoke();
                await NavigationRenderedAsync();
                CheckNavigationState(processes, "second process return " + mode);
                lastProcesses = processes; lastApplications = applicationsState; lastTable = table;
            }

            NavigationRequire(lastProcesses is not null && lastApplications is not null && lastTable is not null, "Navigation state fixture did not run.");
            foreach (var (button, stage) in new[] { (performanceNav, "performance"), (servicesNav, "services"), (hardwareNav, "hardware") }) {
                foreach (bool backToApplications in new[] { true, false }) {
                    App.Trace($"application-navigation start stage {stage} back-to-applications={backToApplications}");
                    if (view != DesktopView.Applications) { new ButtonAutomationPeer(applicationNav).Invoke(); await NavigationRenderedAsync(); }
                    CheckNavigationState(lastApplications!, "application before " + stage);
                    CheckAppTable(lastTable!, "application before " + stage);
                    new ButtonAutomationPeer(button).Invoke(); await NavigationFramesAsync(12); await NavigationRenderedAsync();
                    NavigationRequire(processPage.Visibility == Visibility.Collapsed && navigationRestoreFrame is null && pendingNavigationRestore is not null,
                        $"A hidden process view lost its pending restoration or kept a rendering callback: page={processPage.Visibility};callback={navigationRestoreFrame is not null};pending={pendingNavigationRestore is not null}");
                    if (backToApplications) {
                        new ButtonAutomationPeer(applicationNav).Invoke(); await NavigationRenderedAsync();
                        CheckNavigationState(lastApplications!, "indirect application return via " + stage);
                        CheckAppTable(lastTable!, "indirect application return via " + stage);
                    } else {
                        new ButtonAutomationPeer(processesNav).Invoke(); await NavigationRenderedAsync();
                        CheckNavigationState(lastProcesses!, "indirect process return via " + stage);
                    }
                }
            }

            App.Trace("application-navigation start service query");
            new ButtonAutomationPeer(servicesNav).Invoke(); await NavigationRenderedAsync();
            await SetNavigationQueryAsync("navigation-service-query");
            new ButtonAutomationPeer(applicationNav).Invoke(); await NavigationRenderedAsync();
            CheckNavigationState(lastApplications!, "application return from services");
            CheckAppTable(lastTable!, "application return from services");
            NavigationRequire(servicesModel!.Query == "navigation-service-query", "Restoring application query overwrote the service query: " + servicesModel.Query);
            new ButtonAutomationPeer(servicesNav).Invoke(); await NavigationFramesAsync(12); await NavigationRenderedAsync();
            NavigationRequire(servicesModel.Query == "navigation-service-query" && search.Text == servicesModel.Query,
                $"Returning to Services lost its independent query: service={servicesModel.Query};search={search.Text}");
            await SetNavigationQueryAsync("navigation-service-query-edited");
            new ButtonAutomationPeer(processesNav).Invoke(); await NavigationRenderedAsync();
            CheckNavigationState(lastProcesses!, "process return after user service query");
            NavigationRequire(servicesModel.Query == "navigation-service-query-edited", "A normal service search was suppressed: " + servicesModel.Query);

            App.Trace("application-navigation start ended and reused targets");
            new ButtonAutomationPeer(applicationNav).Invoke();
            await NavigationRenderedAsync();
            var replaced = NavigationProcess(rows[5].Key.Pid, rows[5].ParentPid, rows[5].Name, rows[5].Key.Generation + 10000);
            rows[8].SetStatus(true, false);
            model.ReplayForBenchmark(rows.Select(row => ReferenceEquals(row, rows[5]) ? replaced : row));
            new ButtonAutomationPeer(processesNav).Invoke();
            await NavigationRenderedAsync();
            NavigationRequire(SelectedProcess is null && processList.SelectedItems.Count == 0,
                $"Navigation restored an ended selection or retargeted a reused PID: selected={SelectedProcess?.Key.Pid};count={processList.SelectedItems.Count}");
            App.Trace("Application navigation passed: actual buttons; All/Active/Tree; independent query; application table sort, expanded groups, selection and scroll anchor; service query; indirect hidden returns; reused/ended targets rejected");
        });
    }

    private void SelectNavigationRows(ProcessRow primary, ProcessRow secondary, string stage)
    {
        model.SetHeld(false);
        NavigationRequire(slotsByRow.ContainsKey(primary), $"Navigation fixture row {primary.Key.Pid} is not in the production table ({stage}): " + DescribeProcessTable(primary, secondary));
        SelectProcess(primary, false);
        NavigationRequire(slotsByRow.TryGetValue(secondary, out var slot), $"Navigation fixture row {secondary.Key.Pid} is not in the production table ({stage}): " + DescribeProcessTable(primary, secondary));
        processList.SelectedItems.Add(slot!);
    }

    /// <summary>Which view and mode are active, what the process table holds (count, first PIDs) and where the wanted fixture rows are.</summary>
    private string DescribeProcessTable(params ProcessRow[] wanted) => FormattableString.Invariant(
        $"view={view};mode={model.Mode};held={model.Held};query={model.ProcessQuery};sort={model.SortColumn}/{model.SortDescending};model={model.Processes.Count()};visible={model.VisibleProcesses.Count};slots={slotsByRow.Count};listBound={ReferenceEquals(processList.ItemsSource, processSlots)};page={processPage.Visibility};firstPids={string.Join(",", model.VisibleProcesses.Take(6).Select(row => row.Key.Pid))};wanted={string.Join(";", wanted.Select(row => $"{row.Key.Pid}:{row.Key.Generation}/current={model.IsCurrent(row)}/visible={model.VisibleProcesses.Contains(row)}/slot={slotsByRow.ContainsKey(row)}/ended={row.Ended}"))}");

    private async Task SetNavigationQueryAsync(string text)
    {
        if (search.Text != text) {
            var changed = new TaskCompletionSource();
            void TextChanged(object sender, TextChangedEventArgs args) { if (search.Text == text) changed.TrySetResult(); }
            search.TextChanged += TextChanged;
            try { search.Text = text; await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { search.TextChanged -= TextChanged; }
        }
        await NavigationRenderedAsync();
        NavigationRequire(view == DesktopView.Services ? servicesModel?.Query == text : model.ProcessQuery == text && processQuery == text,
            $"A normal user query did not reach the active view's model: wanted={text};model={model.ProcessQuery};view={processQuery};service={servicesModel?.Query}");
    }

    private async Task ScrollNavigationAsync(ProcessRow row, string stage, double horizontal = 80)
    {
        NavigationRequire(slotsByRow.TryGetValue(row, out var slot), $"Navigation anchor {row.Key.Pid} is not in the production table ({stage}): " + DescribeProcessTable(row));
        processList.ScrollIntoView(slot!, ScrollIntoViewAlignment.Leading);
        processList.UpdateLayout();
        processTable.HorizontalScroll.ChangeView(Math.Min(horizontal, processTable.HorizontalScroll.ScrollableWidth), null, null, true);
        await NavigationRenderedAsync();
    }

    private static string Describe(ProcessNavigationState state) => FormattableString.Invariant(
        $"mode={state.Mode};query={state.Query};sort={state.SortColumn}/{state.Descending};collapsed={state.Collapsed.Length};selection={state.Selection.Length};primary={state.Primary?.Pid};application={state.Application?.Pid};anchor={state.Anchor?.Pid};top={state.AnchorTop};offset={state.VerticalOffset};horizontal={state.HorizontalOffset}");

    private void CheckNavigationState(ProcessNavigationState expected, string stage)
    {
        var actual = CaptureProcessNavigation();
        App.Trace("application-navigation " + stage + ";" + Describe(actual));
        string detail = stage + "; expected " + Describe(expected) + "; actual " + Describe(actual) + "; model query=" + model.ProcessQuery;
        NavigationRequire(actual.Mode == expected.Mode && actual.Query == expected.Query && model.ProcessQuery == expected.Query
            && actual.SortColumn == expected.SortColumn && actual.Descending == expected.Descending
            && actual.Collapsed.ToHashSet().SetEquals(expected.Collapsed)
            && actual.Primary == expected.Primary && actual.Selection.ToHashSet().SetEquals(expected.Selection)
            && actual.Application == expected.Application, "Independent navigation state was not restored: " + detail);
        // In Applications the process table is hidden; its scroll position is not what the user sees (see CheckAppTable).
        if (expected.Mode == ProcessMode.Applications) return;
        NavigationRequire(actual.Anchor == expected.Anchor && Math.Abs(actual.AnchorTop - expected.AnchorTop) < 1
            && Math.Abs(actual.HorizontalOffset - expected.HorizontalOffset) < 1, "Navigation changed the actual visible anchor: " + detail);
        CheckNavigationHeadings(expected, stage);
    }

    private static string LineId(GroupLine line) => line.Process is { } row ? "process:" + row.Key.Pid : "group:" + ((ProcessKey)line.Group).Pid;

    private (GroupLine Line, double Top)? FirstVisibleAppLine()
    {
        if (appsPane.Visibility != Visibility.Visible || appsList.ItemsPanelRoot is not { } panel) return null;
        (GroupLine Line, double Top)? first = null;
        foreach (var child in panel.Children) {
            if (child is not FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } container
                || appsList.ItemFromContainer(container) is not GroupLine line) continue;
            var bounds = container.TransformToVisual(appsList).TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (!double.IsFinite(bounds.Top) || bounds.Bottom <= 0 || bounds.Top >= appsList.ActualHeight) continue;
            if (first is null || bounds.Top < first.Value.Top) first = (line, bounds.Top);
        }
        return first;
    }

    private AppTableState CaptureAppTable()
    {
        var anchor = FirstVisibleAppLine();
        return new(appSortColumn, appSortDescending, appHeaders.Select(header => header.Text.Text).ToArray(), model.Applications.Selected?.Key,
            SelectedProcess?.Key, appsList.SelectedItem is GroupLine selected ? LineId(selected) : null,
            anchor is { } first ? LineId(first.Line) : null, anchor?.Top ?? 0, Descendant<ScrollViewer>(appsList)?.VerticalOffset ?? 0, appItems.Count);
    }

    private static string DescribeAppTable(AppTableState state) => FormattableString.Invariant(
        $"sort={state.SortColumn}/{state.Descending};headers={string.Join("|", state.Headers)};group={state.SelectedGroup?.Pid};process={state.SelectedProcess?.Pid};line={state.SelectedLine};anchor={state.AnchorLine};top={state.AnchorTop};offset={state.VerticalOffset};lines={state.Lines}");

    private void CheckAppTable(AppTableState expected, string stage)
    {
        var actual = CaptureAppTable();
        App.Trace("application-table " + stage + ";" + DescribeAppTable(actual));
        string detail = stage + "; expected " + DescribeAppTable(expected) + "; actual " + DescribeAppTable(actual);
        NavigationRequire(actual.SortColumn == expected.SortColumn && actual.Descending == expected.Descending && actual.Headers.SequenceEqual(expected.Headers)
            && actual.SelectedGroup == expected.SelectedGroup && actual.SelectedProcess == expected.SelectedProcess
            && actual.SelectedLine == expected.SelectedLine && actual.Lines == expected.Lines, "The application table lost its sort, selection or rows: " + detail);
        NavigationRequire(actual.AnchorLine == expected.AnchorLine && Math.Abs(actual.AnchorTop - expected.AnchorTop) < 1
            && Math.Abs(actual.VerticalOffset - expected.VerticalOffset) < 1, "The application table changed its visible scroll position: " + detail);
    }

    private async Task SortApplicationTableAsync(int column)
    {
        new ButtonAutomationPeer(appHeaders[column].Button).Invoke();
        await NavigationRenderedAsync();
    }

    private void RequireApplicationGroups(ProcessKey[] expected, string stage)
    {
        var actual = appItems.Where(line => line.IsGroup).Select(line => (ProcessKey)line.Group).ToArray();
        string Pids(IEnumerable<ProcessKey> keys) => string.Join(",", keys.Select(key => key.Pid));
        NavigationRequire(actual.SequenceEqual(expected), $"The application table lists its groups in another order ({stage}): expected {Pids(expected)}; actual {Pids(actual)}");
    }

    private Button NavigationSortButton(int id) => processTable.Header.Children.Select(cell => Descendant<Button>(cell)).OfType<Button>()
        .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == "process-column-" + id)
        ?? throw new InvalidOperationException("Actual process sort heading is missing: " + id);

    private void CheckNavigationHeadings(ProcessNavigationState expected, string stage)
    {
        foreach (var column in processTable.Columns.Items) {
            var button = NavigationSortButton(column.Id);
            string arrow = ProcessTable.SortMark(column.Id == expected.SortColumn, processTable.Held, expected.Descending);
            string order = column.Id == expected.SortColumn ? expected.Descending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : Loc.T(", seřadit");
            NavigationRequire(processTable.HeadingText(column.Id) == column.Title + arrow
                && AutomationProperties.GetName(button).StartsWith(column.Title, StringComparison.Ordinal)
                && AutomationProperties.GetName(button).EndsWith(order, StringComparison.Ordinal),
                $"Actual sort heading or its automation name did not restore: {stage}/{column.Id}; heading={processTable.HeadingText(column.Id)};name={AutomationProperties.GetName(button)}");
        }
    }

    /// <summary>
    /// Calls <paramref name="onFrame"/> on every composition frame and on a 16 ms timer: with Tick suspended and nothing changing
    /// the view raises no Rendering events, so the timer is what keeps the waits below moving.
    /// </summary>
    private IDisposable NavigationFrames(Action onFrame)
    {
        void Frame(object? sender, object args) => onFrame();
        var timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) => onFrame();
        CompositionTarget.Rendering += Frame; timer.Start();
        return new Disposer(() => { CompositionTarget.Rendering -= Frame; timer.Stop(); });
    }

    private sealed class Disposer(Action dispose) : IDisposable { public void Dispose() => dispose(); }

    private async Task NavigationFramesAsync(int count)
    {
        var rendered = new TaskCompletionSource(); int frames = 0;
        using (NavigationFrames(() => { if (++frames >= count) rendered.TrySetResult(); })) {
            try { await rendered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { throw new TimeoutException($"Navigation waited for {count} frames and saw {frames}: view={view};mode={model.Mode}"); }
        }
    }

    /// <summary>True when the viewer and every ancestor is visible; a collapsed viewer never reports the end of a view change.</summary>
    private static bool Shown(ScrollViewer scroll)
    {
        for (DependencyObject? item = scroll; item is not null; item = VisualTreeHelper.GetParent(item))
            if (item is UIElement { Visibility: Visibility.Collapsed }) return false;
        return scroll.IsLoaded;
    }

    private async Task NavigationRenderedAsync([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var ready = new TaskCompletionSource();
        processList.UpdateLayout();
        var viewers = new (string Owner, ScrollViewer? Scroll)[] { ("processList", Descendant<ScrollViewer>(processList)),
            ("processTable.horizontal", processTable.HorizontalScroll), ("appsList", Descendant<ScrollViewer>(appsList)) }
            .Where(item => item.Scroll is not null).Select(item => (item.Owner, Scroll: item.Scroll!)).DistinctBy(item => item.Scroll).ToArray();
        var changing = new HashSet<ScrollViewer>();
        double[] previous = [];
        int settled = 0, frames = 0, changes = 0; bool contentReady = false, unchanged = false;
        void Changing(object? sender, ScrollViewerViewChangingEventArgs args) { if (sender is ScrollViewer scroll) changing.Add(scroll); settled = 0; }
        void Changed(object? sender, ScrollViewerViewChangedEventArgs args) { if (!args.IsIntermediate && sender is ScrollViewer scroll) changing.Remove(scroll); }
        void Frame()
        {
            ++frames;
            var shown = viewers.Where(item => Shown(item.Scroll)).ToArray();
            var values = shown.SelectMany(item => new[] { item.Scroll.VerticalOffset, item.Scroll.HorizontalOffset,
                item.Scroll.ViewportHeight, item.Scroll.ExtentHeight, item.Scroll.ViewportWidth, item.Scroll.ExtentWidth }).ToArray();
            contentReady = processPage.Visibility != Visibility.Visible || Descendant<ScrollViewer>(view == DesktopView.Applications ? appsList : processList) is not null;
            unchanged = values.SequenceEqual(previous);
            if (!unchanged) ++changes;
            bool stable = contentReady && navigationRestoreFrame is null && !shown.Any(item => changing.Contains(item.Scroll)) && unchanged;
            settled = stable ? settled + 1 : 0;
            previous = values;
            if (settled >= 2) ready.TrySetResult();
        }
        string Viewers() => string.Join(" | ", viewers.Select(item => FormattableString.Invariant(
            $"{item.Owner}: shown={Shown(item.Scroll)};scrolling={changing.Contains(item.Scroll)};offset={item.Scroll.VerticalOffset:F0}/{item.Scroll.HorizontalOffset:F0};scrollable={item.Scroll.ScrollableHeight:F0}/{item.Scroll.ScrollableWidth:F0};extent={item.Scroll.ExtentHeight:F0}x{item.Scroll.ExtentWidth:F0};viewport={item.Scroll.ViewportHeight:F0}x{item.Scroll.ViewportWidth:F0};size={item.Scroll.ActualWidth:F0}x{item.Scroll.ActualHeight:F0}")));
        foreach (var item in viewers) { item.Scroll.ViewChanging += Changing; item.Scroll.ViewChanged += Changed; }
        try {
            using (NavigationFrames(Frame)) {
                try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) {
                    throw new TimeoutException($"Navigation render wait (line {line}) timed out: view={view};mode={model.Mode};page={processPage.Visibility};frames={frames};valueChanges={changes};settled={settled};contentReady={contentReady};lastUnchanged={unchanged};restoreCallback={navigationRestoreFrame is not null};pendingRestore={(pendingNavigationRestore is { } pending ? Describe(pending) : "none")};visible={model.VisibleProcesses.Count};slots={slotsByRow.Count};appLines={appItems.Count};viewers=[{Viewers()}]");
                }
            }
        } finally {
            foreach (var item in viewers) { item.Scroll.ViewChanging -= Changing; item.Scroll.ViewChanged -= Changed; }
        }
    }

    private static ProcessApplicationInfo NavigationApplication(ProcessRow row, string title)
        => new((ulong)row.Key.Pid, row.Key, null, title, "", "", SampleState.Unavailable, SampleState.Unavailable);

    private static unsafe ProcessRow NavigationProcess(uint pid, uint parent, string name, ulong generation = 0, double cpu = 1, ulong workingBytes = 0)
    {
        if (generation == 0) generation = pid;
        var row = new ProcessRow(new(new(51, 52), pid, GenerationKind.CreationTime, generation));
        row.SetCreatedTime(generation);
        fixed (char* text = name) row.Update(new ProcessInfo {
            Pid = pid, ParentPid = parent, Generation = generation, GenerationKind = GenerationKind.CreationTime,
            Name = new String16 { Data = text, Length = (uint)name.Length }, WorkingSetBytes = workingBytes == 0 ? pid : workingBytes,
            CpuPercent = new Metric { Value = cpu, State = SampleState.Valid, Source = MetricSource.NativeProcess },
            ReadIoBytesPerSecond = new Metric { Value = pid, State = SampleState.Valid, Source = MetricSource.NativeProcess }
        });
        return row;
    }

    private static void NavigationRequire(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

internal sealed partial class ApplicationGroupModel
{
    internal Action PreserveNavigationInventory()
    {
        var oldInventory = inventory; var oldSelected = selected; var oldGroups = groups.ToArray(); var oldVisible = Visible.ToArray();
        long oldReceived = receivedAt; bool oldPartial = partial, oldMissing = missingLinks; string oldError = Error;
        return () => {
            inventory = oldInventory; selected = oldSelected; receivedAt = oldReceived; partial = oldPartial; missingLinks = oldMissing; Error = oldError;
            groups.Clear(); foreach (var pair in oldGroups) groups.Add(pair.Key, pair.Value);
            ApplyVisible(oldVisible);
        };
    }
}
