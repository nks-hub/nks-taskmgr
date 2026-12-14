using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal static class ContextListSelection
{
    internal static object? Select(ListView list, object? item)
    {
        if (item is null || !list.Items.Contains(item)) return null;
        if (list.SelectionMode == ListViewSelectionMode.Single) {
            // WinUI rejects SelectedItems mutations when CanSelectMultiple is false.
            list.SelectedItem = item;
            return ReferenceEquals(list.SelectedItem, item) ? item : null;
        }
        if (!list.SelectedItems.Contains(item)) {
            list.SelectedItems.Clear();
            list.SelectedItem = item;
        }
        return item;
    }

    internal static object? FromSource(ListView list, DependencyObject? source, bool keyboard)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node)) {
            if (ReferenceEquals(node, list)) return keyboard ? Select(list, list.SelectedItem) : null;
            if (node is not ListViewItem container) continue;
            return Select(list, list.ItemFromContainer(container));
        }
        return null;
    }
}

internal sealed class ProcessContextSnapshot(ListView list)
{
    private sealed record Target(ProcessRow Row, ProcessKey Key, ulong Created);
    private readonly Target[] targets = list.SelectedItems.OfType<ProcessSlot>()
        .Select(slot => new Target(slot.Row, slot.Row.Key, slot.Row.Created100ns)).ToArray();
    internal int Count => targets.Length;
    internal ProcessRow? Single => targets.Length == 1 ? targets[0].Row : null;
    internal bool Matches(MonitorModel model, ListView selection)
    {
        if (targets.Length == 0 || selection.SelectedItems.Count != targets.Length) return false;
        var rows = selection.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row).ToArray();
        return rows.Length == targets.Length && targets.All(target => model.IsCurrent(target.Row)
            && target.Row.Key == target.Key && target.Row.Created100ns == target.Created && rows.Contains(target.Row));
    }
}

internal sealed class ServiceContextSnapshot(ServiceRow row)
{
    private readonly string name = row.Name, title = row.Title;
    private readonly uint state = row.State, pid = row.Pid;
    private readonly ServiceConfiguration config = row.Config;
    internal ServiceRow Row => row;
    internal bool Matches(ServiceRow? current, ListView selection) => ReferenceEquals(current, row)
        && ReferenceEquals(selection.SelectedItem, row)
        && row.Name == name && row.Title == title && row.State == state && row.Pid == pid && row.Config == config;
}

public sealed partial class MainWindow
{
    private MenuFlyout? activeContextMenu;

    private void InitializeContextMenus()
    {
        processList.ContextRequested += ProcessContextRequested;
        appsList.ContextRequested += ApplicationContextRequested;
        processList.PreviewKeyDown += ProcessListKeyDown; appsList.PreviewKeyDown += ProcessListKeyDown;
        serviceList.PreviewKeyDown += (_, args) => {
            if (args.Handled || ShortcutModifier(Windows.System.VirtualKey.Menu) || serviceList.SelectedItem is not ServiceRow row) return;
            bool control = ShortcutModifier(Windows.System.VirtualKey.Control);
            if (args.Key == Windows.System.VirtualKey.C && control) CopyText(string.Join('\t', row.Title, row.Name, row.StateText, row.PidText));
            else if (args.Key == Windows.System.VirtualKey.Enter && !control) {
                // The same command as the button of the detail, which says why it cannot run.
                if (serviceHost.IsEnabled) InvokeContextButton(serviceHost); else if (ToolTipService.GetToolTip(serviceHost) is string reason) Note(reason);
            } else return;
            args.Handled = true;
        };
        startupList.PreviewKeyDown += (_, args) => {
            if (args.Handled || args.Key != Windows.System.VirtualKey.C || !ShortcutModifier(Windows.System.VirtualKey.Control) || ShortcutModifier(Windows.System.VirtualKey.Menu)
                || SelectedStartup() is not { } row) return;
            CopyText(string.Join('\t', startupColumns.Select(id => StartupCellText(row, id)))); args.Handled = true;
        };
        usersList.PreviewKeyDown += (_, args) => {
            if (args.Handled || args.Key != Windows.System.VirtualKey.C || !ShortcutModifier(Windows.System.VirtualKey.Control) || ShortcutModifier(Windows.System.VirtualKey.Menu)) return;
            var lines = usersList.SelectedItems.OfType<GroupLine>().ToArray();
            if (lines.Length == 0) return;
            CopyText(string.Join("\r\n", lines.Select(line => string.Join('\t', line.Title, line.State, line.Cpu, line.Memory, line.Disk, line.Network)))); args.Handled = true;
        };
        foreach (var list in new[] { processList, appsList, serviceList, usersList, startupList, resourceList }) list.CharacterReceived += TypeAhead;
        serviceList.ContextRequested += ServiceContextRequested;
        resourceList.ContextRequested += ResourceContextRequested;
        performancePage.ContextRequested += ChartContextRequested;
        Closed += (_, _) => { activeContextMenu?.Hide(); activeContextMenu = null; };
    }

    private static T? ContextAncestor<T>(DependencyObject? source, DependencyObject boundary) where T : DependencyObject
    {
        for (var node = source; node is not null && !ReferenceEquals(node, boundary); node = VisualTreeHelper.GetParent(node))
            if (node is T value) return value;
        return null;
    }

    private static object? ContextRow(ListView list, ContextRequestedEventArgs args)
    {
        bool pointer = args.TryGetPosition(list, out _);
        var source = pointer ? args.OriginalSource as DependencyObject
            : FocusManager.GetFocusedElement(list.XamlRoot) as DependencyObject;
        return ContextListSelection.FromSource(list, source, !pointer);
    }

    private void ShowContextMenu(MenuFlyout menu, FrameworkElement owner, ContextRequestedEventArgs args)
    {
        activeContextMenu?.Hide(); activeContextMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(activeContextMenu, menu)) activeContextMenu = null; };
        if (args.TryGetPosition(owner, out var point)) menu.ShowAt(owner, new FlyoutShowOptions { Position = point });
        else if (owner is ListView list) {
            var focused = FocusManager.GetFocusedElement(list.XamlRoot) as DependencyObject;
            var container = ContextAncestor<ListViewItem>(focused, list);
            menu.ShowAt(container ?? list.ContainerFromItem(list.SelectedItem) as FrameworkElement ?? list);
        }
        else menu.ShowAt(owner);
        args.Handled = true;
    }

    private static MenuFlyoutItem ContextItem(string text, string id, bool enabled, Action invoke)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += (_, _) => { if (item.IsEnabled) invoke(); };
        return item;
    }

    /// <summary>
    /// Puts related commands of a context menu into one submenu, so that the menu itself stays short. A submenu whose commands
    /// are all unavailable is unavailable as a whole, and one without commands is left out.
    /// </summary>
    private static void AddContextGroup(MenuFlyout menu, string text, string id, IEnumerable<MenuFlyoutItemBase> items)
    {
        var group = new MenuFlyoutSubItem { Text = text };
        foreach (var item in items) group.Items.Add(item);
        if (group.Items.Count == 0) return;
        group.IsEnabled = group.Items.Any(item => item is not MenuFlyoutSeparator && item.IsEnabled);
        AutomationProperties.SetAutomationId(group, id);
        menu.Items.Add(group);
    }

    private static void InvokeContextButton(Button button)
    {
        if (button.IsEnabled && button.Visibility == Visibility.Visible) new ButtonAutomationPeer(button).Invoke();
    }

    private void ProcessContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view is not (DesktopView.Processes or DesktopView.Applications)) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        if (ContextRow(processList, args) is not ProcessSlot slot) return;
        // A menu opened by the pointer knows the cell under it; one opened from the keyboard has no cell.
        (ProcessRow Row, int Column)? cell = args.TryGetPosition(processTable.Header, out var point) && processTable.Columns.ColumnAt(point.X) is int column
            ? (slot.Row, column) : null;
        long perfBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        var built = ProcessContextMenu(cell);
        ShowContextMenu(built, processList, args);
        PerfLog.Instance?.Source("ctx.handler", perfBegan);
    }

    /// <summary>Aplikace keeps the process selection in step with its own rows, so the process commands apply to the row under the pointer.</summary>
    private void ApplicationContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Applications) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        var line = args.TryGetPosition(appsList, out _) ? LineFrom(args.OriginalSource) : appsList.SelectedItem as GroupLine;
        if (line is null || !appItems.Contains(line)) return;
        if (!ReferenceEquals(appsList.SelectedItem, line)) appsList.SelectedItem = line;
        if (line.Window is { } window) { ShowContextMenu(WindowContextMenu(window), appsList, args); return; }
        if (processList.SelectedItems.Count > 0) ShowContextMenu(ProcessContextMenu(), appsList, args);
    }

    /// <summary>
    /// The menu of a process row: ending it, its details and its file first, everything else in submenus by purpose.
    /// </summary>
    private MenuFlyout ProcessContextMenu((ProcessRow Row, int Column)? cell = null)
    {
        long perfBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        var snapshot = new ProcessContextSnapshot(processList);
        bool Current() => (view is DesktopView.Processes or DesktopView.Applications) && snapshot.Matches(model, processList);
        long actionsTotal = 0;
        bool ActionsAvailable() { long t = System.Diagnostics.Stopwatch.GetTimestamp(); RefreshProcessActions(); bool ok = Current() && processActionsButton.IsEnabled; actionsTotal += System.Diagnostics.Stopwatch.GetTimestamp() - t; return ok; }
        var menu = new MenuFlyout();
        var single = snapshot.Single;
        if (view == DesktopView.Applications && model.Applications.Selected is { Windows.Length: > 0 } application) {
            var target = application.Windows.FirstOrDefault(window => window.Owner == single?.Key) ?? application.Windows[0];
            menu.Items.Add(ContextItem(Loc.T("Přepnout na"), "context-app-switch", true, () => SwitchToWindow(target)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        var control = new List<MenuFlyoutItemBase>();
        foreach (var command in MenuActions) {
            bool singleOnly = command is ProcessActionCommand.TerminateTree or ProcessActionCommand.Affinity or ProcessActionCommand.CpuSets;
            var item = ContextItem(ActionTitle(command) + "…", "context-process-" + command.ToString().ToLowerInvariant(),
                ActionsAvailable() && (!singleOnly || snapshot.Count == 1), async () => {
                    if (ActionsAvailable() && (!singleOnly || snapshot.Count == 1)) await StartProcessActionAsync(command);
                });
            if (command is ProcessActionCommand.Terminate or ProcessActionCommand.TerminateTree) menu.Items.Add(item); else control.Add(item);
        }
        PerfLog.Instance?.Source("ctx.actions-items", perfBegan); PerfLog.Instance?.SourceTicks("ctx.actions-refresh", actionsTotal);
        long perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        control.Add(new MenuFlyoutSeparator());
        control.Add(ContextItem(Loc.T("Vytvořit pravidlo pro tento program…"), "context-process-rule", single is not null && RuleSource(single), () => {
            if (Current() && snapshot.Single is { } row && RuleSource(row)) CreateRuleFor(row);
        }));
        // shortcut: an elevated copy would start the shell elevated, so the restart is offered only without elevation; use the Restart Manager when that is needed.
        if (single is not null && !RunningElevated && string.Equals(single.Name, "explorer.exe", StringComparison.OrdinalIgnoreCase) && InOwnSession(single.Key.Pid))
            menu.Items.Add(ContextItem(Loc.T("Restartovat Průzkumníka…"), "context-process-restart-shell", ActionsAvailable(), async () => {
                if (!ActionsAvailable()) return;
                var requested = DateTime.Now;
                await StartProcessActionAsync(ProcessActionCommand.Terminate);
                // The model learns about the end only with a later snapshot; the system knows at once.
                static bool Running(uint pid) {
                    try { using var process = System.Diagnostics.Process.GetProcessById((int)pid); return !process.HasExited; }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
                    catch (System.ComponentModel.Win32Exception) { return true; }
                }
                for (int i = 0; i < 20 && Running(single.Key.Pid); ++i) await Task.Delay(100);
                if (Running(single.Key.Pid)) return;
                // Windows normally starts the shell again by itself, and its taskbar can take more than ten seconds to appear;
                // a second start while that shell process runs would only open a folder window.
                for (int wait = 0; wait < 25; ++wait) {
                    if (FindWindow("Shell_TrayWnd", null) != 0 || ShellStartedSince(requested)) return;
                    await Task.Delay(200);
                }
                ShellOpen(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Podrobnosti procesu…"), "context-process-details", single is not null && CanReadDetails(single), () => {
            if (Current() && snapshot.Single is { } row && CanReadDetails(row)) InvokeContextButton(processDetailsButton);
        }));
        PerfLog.Instance?.Source("ctx.rule-shell-details", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        string? path = single is null ? null : ProcessIcons.ImagePath(single.Key);
        PerfLog.Instance?.Source("ctx.imagepath", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        if (path is not null && !LocalFile(path)) path = null;
        PerfLog.Instance?.Source("ctx.localfile", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        menu.Items.Add(ContextItem(Loc.T("Otevřít umístění souboru"), "context-process-location", path is not null, () => OpenFileLocation(path!)));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddContextGroup(menu, Loc.T("Běh a priorita"), "context-process-control", control);
        PerfLog.Instance?.Source("ctx.items-to-group", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        RefreshProcessDump();
        PerfLog.Instance?.Source("ctx.dump", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        var explore = new List<MenuFlyoutItemBase> {
            ContextItem(Loc.T("Analyzovat řetězec čekání…"), "context-process-wait-chain", single is not null && !single.Ended, async () => {
                if (Current() && snapshot.Single is { Ended: false } row) await AnalyzeWaitChainAsync(row);
            }),
            ContextItem(captureDumpCommand.Text, "context-process-dump", snapshot.Count == 1 && captureDumpCommand.IsEnabled,
                async () => { if (Current()) { RefreshProcessDump(); if (captureDumpCommand.IsEnabled) await CreateProcessDumpAsync(); } }),
            ContextItem(Loc.T("Zobrazit služby procesu"), "context-process-services",
                single is not null && ServiceJump.Allowed(servicesModel is { Time: > 0 }, servicesModel?.HostedServiceNames(single.Key.Pid) ?? ""), () => {
                if (!Current() || snapshot.Single is not { } row) return;
                ShowProcessServices(row.Key.Pid);
            }),
            ContextItem(Loc.T("Najít v položkách Po spuštění"), "context-process-startup", path is not null, () => {
                if (Current() && path is not null) ShowProcessInStartup(path);
            }),
            new MenuFlyoutSeparator(),
            ContextItem(Loc.T("Vlastnosti souboru"), "context-process-properties", path is not null, () => SHObjectProperties(windowHandle, 2, path!, null))
        };
        if (JitDebugger.Available)
            explore.Insert(2, ContextItem(Loc.T("Ladit…"), "context-process-debug", snapshot.Count == 1 && single is { Ended: false }, async () => {
                if (Current() && snapshot.Single is { Ended: false } row) await DebugProcessAsync(row);
            }));
        // An elevated instance would start the browser elevated as well.
        if (!RunningElevated)
            explore.Add(ContextItem(Loc.T("Hledat online"), "context-process-online", single is not null,
                () => ShellOpen("https://www.bing.com/search?q=" + Uri.EscapeDataString(single!.Name))));
        AddContextGroup(menu, Loc.T("Prozkoumat"), "context-process-explore", explore);
        var copy = new MenuFlyoutSubItem { Text = Loc.T("Kopírovat") };
        AutomationProperties.SetAutomationId(copy, "context-process-copy");
        if (cell is { } pointed) {
            // The text is taken as it stood when the menu opened: the value the pointer was on.
            string shown = pointed.Row.CellText(pointed.Column);
            copy.Items.Add(ContextItem(Loc.F("Kopírovat „{0}“", processTable.Columns.Title(pointed.Column)), "context-copy-cell", shown.Length > 0, () => CopyText(shown)));
            copy.Items.Add(new MenuFlyoutSeparator());
        }
        copy.Items.Add(ContextItem(Loc.T("Řádek (Ctrl+C)"), "context-process-copy-row", true, () => { if (Current()) CopyText(ProcessRowsText(ActionSelection())); }));
        copy.Items.Add(ContextItem(Loc.T("Název"), "context-process-copy-name", true, () => { if (Current()) CopyText(string.Join("\r\n", ActionSelection().Select(row => row.Name))); }));
        copy.Items.Add(ContextItem("PID", "context-process-copy-pid", true, () => { if (Current()) CopyText(string.Join("\r\n", ActionSelection().Select(row => row.PidText))); }));
        copy.Items.Add(ContextItem(Loc.T("Cesta k souboru"), "context-process-copy-path", path is not null, () => CopyText(path!)));
        menu.Items.Add(copy);
        PerfLog.Instance?.Source("ctx.explore-copy", perfStep); perfStep = System.Diagnostics.Stopwatch.GetTimestamp();
        AddLeakItems(menu, single, Current);
        PerfLog.Instance?.Source("ctx.leak", perfStep);
        PerfLog.Instance?.Source("ctx.build-total", perfBegan);
        return menu;
    }

    /// <summary>The selected rows as tab-separated text with the visible columns in their current order.</summary>
    private string ProcessRowsText(ProcessRow[] rows)
    {
        var columns = processTable.Columns.Items.Where(column => column.Visible).ToArray();
        static string Cell(ProcessRow row, int id) => id switch {
            0 => row.Name, 1 => row.PidText, 2 => row.TableCpuText, 3 => row.TableWorkingText, 4 => row.TablePrivateText,
            5 => row.TableReadText, 6 => row.TableWriteText, 7 => row.TableNetworkText, 8 => row.ThreadsText, 9 => row.HandlesText, 10 => row.GpuText,
            _ => row.ExtraText(id)
        };
        // The selection keeps the order in which rows were selected; the copy follows the order on screen.
        var position = new Dictionary<ProcessRow, int>();
        for (int i = 0; i < model.VisibleProcesses.Count; ++i) position[model.VisibleProcesses[i]] = i;
        if (model.Mode != ProcessMode.Applications) rows = rows.OrderBy(row => position.GetValueOrDefault(row, int.MaxValue)).ToArray();
        var text = new System.Text.StringBuilder(string.Join('\t', columns.Select(column => column.Title)));
        foreach (var row in rows) text.Append("\r\n").AppendJoin('\t', columns.Select(column => Cell(row, column.Id)));
        return text.ToString();
    }

    /// <summary>True when the process runs in this application's session; the shell of another signed-in user is not ours to restart.</summary>
    private static bool InOwnSession(uint pid)
    {
        try {
            using var target = System.Diagnostics.Process.GetProcessById((int)pid);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return target.SessionId == self.SessionId;
        } catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>True when an explorer.exe of this session started after <paramref name="time"/>.</summary>
    private static bool ShellStartedSince(DateTime time)
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        bool started = false;
        foreach (var other in System.Diagnostics.Process.GetProcessesByName("explorer")) {
            using (other) {
                try { started |= other.SessionId == self.SessionId && other.StartTime > time; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return started;
    }

    /// <summary>
    /// Starts a Windows tool by its full System32 path. An elevated copy starts it without the shell, because file associations and
    /// the search path come from places a standard-rights program can change.
    /// </summary>
    private void OpenSystemTool(string file, string arguments)
    {
        try {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments) {
                UseShellExecute = !RunningElevated, WorkingDirectory = Environment.SystemDirectory })?.Dispose();
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Note(error.Message); }
    }

    private void ShellOpen(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Note(error.Message); }
    }

    [System.Runtime.InteropServices.LibraryImport("shell32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SHObjectProperties(nint window, uint type, string name, string? page);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial nint FindWindow(string? className, string? windowName);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint window, int command);

    /// <summary>Brings the application's window forward like Task Manager's Switch to; a handle that another process reused is left alone.</summary>
    private void SwitchToWindow(ProcessApplicationInfo target)
    {
        nint window = (nint)target.Window;
        uint pid = 0;
        if (!IsWindow(window) || GetWindowThreadProcessId(window, out pid) == 0 || pid != target.Owner.Pid && pid != target.Host?.Pid) {
            Note(Loc.T("Okno aplikace už neexistuje.")); return;
        }
        // ShowWindow would wait for a hung window to take the message; the asynchronous call does not.
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        SetForegroundWindow(window);
        // An always-on-top window would keep covering the application it just switched to.
        if (minimizeOnUse || windowPresenter.IsAlwaysOnTop) windowPresenter.Minimize();
    }

    private async Task SetServiceStartTypeAsync(ServiceRow row, ServiceStartTypes.Choice choice)
    {
        if (serviceActionBusy || processActionBusy || runTaskOpen || shortcutsOpen) return;
        serviceActionBusy = true; RefreshServiceActions();
        try {
            if (choice == ServiceStartTypes.Choice.Disabled) {
                var confirm = Appearance.Dialog(new ContentDialog {
                    Title = Loc.F("Zakázat službu {0}?", row.Title), XamlRoot = root.XamlRoot,
                    Content = ServiceActionText(Loc.T("Windows ji pak nespustí ani na žádost jiných služeb nebo aplikací. Typ spouštění jde později vrátit."), 0xe9eef0),
                    PrimaryButtonText = Loc.T("Zakázat"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close
                });
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            }
            uint error = await Task.Run(() => ServiceStartTypes.Change(row.Name, choice));
            if (error == 5 && !RunningElevated) {
                await OfferRestartElevatedAsync(Loc.F("Typ spouštění služby „{0}“ může změnit jen správce.", row.Title)); return;
            }
            Note(error == 0 ? Loc.F("Služba {0} se teď spouští: {1}", row.Title, ServiceStartTypes.Text(choice))
                : Loc.F("Typ spouštění nelze změnit: {0}", new System.ComponentModel.Win32Exception((int)error).Message));
        } finally { serviceActionBusy = false; RefreshServiceActions(); }
    }

    private bool CopyText(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage(); package.SetText(text);
        // Another program can hold the clipboard open for a moment; that must not end the application.
        try { Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package); }
        catch (System.Runtime.InteropServices.COMException) { Note(Loc.T("Schránku právě používá jiný program, zkuste to znovu.")); return false; }
        Note(Loc.T("Zkopírováno do schránky."));
        return true;
    }

    /// <summary>Delete ends the selected processes, Enter opens their details and Ctrl+C copies the rows; shared by Procesy and Aplikace.</summary>
    private void ProcessListKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || ShortcutModifier(Windows.System.VirtualKey.Menu)) return;
        bool control = ShortcutModifier(Windows.System.VirtualKey.Control);
        if (ReferenceEquals(sender, appsList) && appsList.SelectedItem is GroupLine { Window: { } line } && WindowLineKey(line, args.Key, control)) { args.Handled = true; return; }
        if (args.Key == Windows.System.VirtualKey.Delete && !control) {
            RefreshProcessActions();
            bool wholeGroup = ReferenceEquals(sender, appsList) && appsList.SelectedItem is GroupLine { IsGroup: true, Group: ProcessKey groupKey }
                && model.Applications.Visible.FirstOrDefault(group => group.Key == groupKey) is { } application
                && GroupEnd.UsesTree(true, application.Members.Count(member => !member.Ended));
            if (processActionsButton.IsEnabled) _ = StartProcessActionAsync(wholeGroup ? ProcessActionCommand.TerminateTree : ProcessActionCommand.Terminate);
        } else if (args.Key == Windows.System.VirtualKey.Enter && !control) InvokeContextButton(processDetailsButton);
        else if (args.Key == Windows.System.VirtualKey.C && control && ReferenceEquals(sender, appsList) && appsList.SelectedItem is GroupLine { IsGroup: true } group)
            CopyText(string.Join('	', group.Title, group.Cpu, group.Memory, group.Disk, group.Network, group.Gpu));
        else if (args.Key == Windows.System.VirtualKey.C && control && ActionSelection() is { Length: > 0 } rows) CopyText(ProcessRowsText(rows));
        else return;
        args.Handled = true;
    }

    private string typeAheadText = "";
    private long typeAheadAt;

    /// <summary>Typing in a list jumps to the next row whose name starts with the typed text; a pause of a second starts a new text.</summary>
    private void TypeAhead(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        long now = Environment.TickCount64;
        // A space that does not continue typed text stays with the list, which uses it for selection.
        if (args.Handled || sender is not ListView list || char.IsControl(args.Character) || char.IsWhiteSpace(args.Character) && now - typeAheadAt > 1000
            || ShortcutModifier(Windows.System.VirtualKey.Control) || ShortcutModifier(Windows.System.VirtualKey.Menu)) return;
        typeAheadText = now - typeAheadAt > 1000 ? args.Character.ToString() : typeAheadText + args.Character; typeAheadAt = now;
        static string Name(object? item) => item switch {
            ProcessSlot slot => ProcessNames.Leading(slot.Row.Description, slot.Row.Name), GroupLine line => line.Title, ServiceRow service => service.Title,
            ResourceRow resource => resource.Title, ListViewItem { Tag: StartupRow startup } => startup.Title, ConnectionLine connection => connection.ProcessText, _ => ""
        };
        // One letter pressed again steps through the rows that start with it; longer text stays on the current row while it still matches.
        bool repeated = typeAheadText.All(letter => char.ToUpperInvariant(letter) == char.ToUpperInvariant(typeAheadText[0]));
        string wanted = repeated ? typeAheadText[..1] : typeAheadText;
        int count = list.Items.Count, start = Math.Max(list.SelectedIndex, 0) + (repeated ? 1 : 0);
        for (int i = 0; i < count; ++i) {
            var item = list.Items[(start + i) % count];
            if (!Name(item).StartsWith(wanted, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (ContextListSelection.Select(list, item) is null) return;
            // ScrollIntoView realizes the row only on the next layout pass; without it the focus would stay on the old row.
            list.ScrollIntoView(item); list.UpdateLayout(); (list.ContainerFromItem(item) as Control)?.Focus(FocusState.Keyboard);
            args.Handled = true; return;
        }
    }

    private static bool ShortcutModifier(Windows.System.VirtualKey key) =>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private bool runTaskOpen;

    /// <summary>Asks for a command and starts it through the shell, optionally elevated.</summary>
    private async Task RunNewTaskAsync()
    {
        // A second ContentDialog cannot open while a process or service action waits for its own.
        if (runTaskOpen || shortcutsOpen || processActionBusy || serviceActionBusy || userActionBusy) return;
        runTaskOpen = true;
        try {
            var command = new TextBox { Header = Loc.T("Program, složka, dokument nebo adresa:"), FontSize = 12, MinWidth = 360 };
            AutomationProperties.SetAutomationId(command, "run-task-command");
            var elevated = new CheckBox { Content = Loc.T("Spustit s právy správce"), FontSize = 12, IsChecked = RunningElevated, IsEnabled = !RunningElevated };
            AutomationProperties.SetAutomationId(elevated, "run-task-elevated");
            var failure = ServiceActionText("", 0xe9eef0); failure.Visibility = Visibility.Collapsed;
            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(command); body.Children.Add(elevated); body.Children.Add(failure);
            var dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Spustit novou úlohu"), XamlRoot = root.XamlRoot, Content = body, PrimaryButtonText = Loc.T("Spustit"),
                CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false
            });
            command.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = command.Text.Trim().Length > 0;
            dialog.PrimaryButtonClick += (_, click) => {
                var (file, arguments) = SplitCommand(command.Text);
                try {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) {
                        UseShellExecute = true, Verb = elevated.IsChecked == true && !RunningElevated ? "runas" : "",
                        // An elevated start must not find a program planted in the user's folder before the system one.
                        WorkingDirectory = RunningElevated || elevated.IsChecked == true ? Environment.SystemDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    })?.Dispose();
                } catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223) {
                    // The UAC prompt was declined; the dialog stays open with the typed command.
                    click.Cancel = true;
                } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) {
                    // The runtime wraps the Windows message in an English sentence; the system text alone is in the user's language.
                    failure.Text = error is System.ComponentModel.Win32Exception native ? new System.ComponentModel.Win32Exception(native.NativeErrorCode).Message : error.Message;
                    Announce(failure, AutomationLiveSetting.Assertive);
                    failure.Visibility = Visibility.Visible; click.Cancel = true;
                }
            };
            await dialog.ShowAsync();
        } finally { runTaskOpen = false; }
    }

    /// <summary>
    /// Splits a typed command into the file and its arguments: a quoted file, a whole existing path, or the text before the first space.
    /// shortcut: an unquoted path with spaces followed by arguments is not recognized, quote the path then.
    /// </summary>
    internal static (string File, string Arguments) SplitCommand(string text)
    {
        text = Environment.ExpandEnvironmentVariables(text.Trim());
        if (text.StartsWith('"') && text.IndexOf('"', 1) is > 0 and var quote) return (text[1..quote], text[(quote + 1)..].Trim());
        int space = text.IndexOf(' ');
        if (space <= 0 || File.Exists(text) || Directory.Exists(text)) return (text, "");
        return (text[..space], text[(space + 1)..].Trim());
    }

    private void ServiceContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Services) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        if (ContextRow(serviceList, args) is not ServiceRow row) return;
        var snapshot = new ServiceContextSnapshot(row);
        bool Current() => view == DesktopView.Services && snapshot.Matches(servicesModel?.Find(row.Name), serviceList);
        bool Available(ServiceAction action) {
            RefreshServiceActions();
            return Current() && serviceActionCommands.TryGetValue(action, out var original) && original.IsEnabled;
        }
        var menu = new MenuFlyout();
        foreach (var action in new[] { ServiceAction.Start, ServiceAction.Stop, ServiceAction.Restart })
            menu.Items.Add(ContextItem(ServiceActionTitle(action) + "…", "context-service-" + action.ToString().ToLowerInvariant(), Available(action),
                async () => { if (Available(action)) await StartServiceActionAsync(action); }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Závislosti služby"), "context-service-dependencies", Current(), () => {
            if (Current()) InvokeContextButton(serviceDependenciesTab);
        }));
        var host = servicesModel?.HostToShow(model);
        var hostKey = host?.Key;
        menu.Items.Add(ContextItem(Loc.T("Otevřít hostitelský proces"), "context-service-host", Current() && serviceHost.IsEnabled && host is not null, () => {
            if (Current() && host is not null && host.Key == hostKey && model.IsCurrent(host)
                && ReferenceEquals(servicesModel?.HostToShow(model), host)) InvokeContextButton(serviceHost);
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        var startType = new MenuFlyoutSubItem { Text = Loc.T("Typ spouštění") };
        AutomationProperties.SetAutomationId(startType, "context-service-start-type");
        var current = ServiceStartTypes.Of(row.Config);
        foreach (var choice in new[] { ServiceStartTypes.Choice.Automatic, ServiceStartTypes.Choice.AutomaticDelayed, ServiceStartTypes.Choice.Manual, ServiceStartTypes.Choice.Disabled }) {
            var item = new ToggleMenuFlyoutItem { Text = ServiceStartTypes.Text(choice), IsChecked = current == choice, IsEnabled = current is not null && !serviceActionBusy };
            AutomationProperties.SetAutomationId(item, "context-service-start-" + choice.ToString().ToLowerInvariant());
            item.Click += async (_, _) => { item.IsChecked = current == choice; if (Current() && current != choice) await SetServiceStartTypeAsync(row, choice); };
            startType.Items.Add(item);
        }
        menu.Items.Add(startType);
        menu.Items.Add(ContextItem(Loc.T("Smazat službu…"), "context-service-delete", Current(), async () => { if (Current()) await DeleteServiceAsync(row); }));
        menu.Items.Add(ContextItem(Loc.T("Obnovit smazané…"), "context-service-restore", true, async () => await RestoreDeletedAsync()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Kopírovat název"), "context-service-copy", true, () => CopyText(row.Name)));
        menu.Items.Add(ContextItem(Loc.T("Otevřít Služby Windows"), "context-service-console", true, () => OpenSystemTool("mmc.exe", "\"" + Path.Combine(Environment.SystemDirectory, "services.msc") + "\"")));
        AddRowNoteItems(menu, "service", RowNotes.ServiceKey(row.Name), row.Title, () => ServiceNoteChanged(row.Name));
        AddCsvItem(menu);
        ShowContextMenu(menu, serviceList, args);
    }

    private bool ResourceContextCurrent(ResourceRow row) => view == DesktopView.Performance
        && ReferenceEquals(resourceList.SelectedItem, row) && ReferenceEquals(selectedResource, row)
        && model.AllResources.Any(current => ReferenceEquals(current, row));

    private void ResourceContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Performance) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        var tile = ContextRow(resourceList, args) as ResourceRow;
        var menu = tile is null ? new MenuFlyout() : PerformanceContextMenu(tile);
        if (tile is null) { AddDeviceItems(menu, menu.Items, null); AddNetworkItems(menu.Items); }
        else {
            // Beside the commands of the resource itself the device list gets one submenu.
            var list = new List<MenuFlyoutItemBase>();
            AddDeviceItems(menu, list, tile); AddNetworkItems(list);
            menu.Items.Add(new MenuFlyoutSeparator());
            AddContextGroup(menu, Loc.T("Seznam zařízení"), "context-performance-devices", list);
        }
        ShowContextMenu(menu, resourceList, args);
    }

    private void ChartContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Performance || selectedResource is not { } resource) return;
        var source = args.TryGetPosition(performancePage, out _) ? args.OriginalSource as DependencyObject
            : FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject;
        if (ContextAncestor<ChartView>(source, performancePage) is not { } plot || !ResourceContextCurrent(resource)) return;
        ShowContextMenu(PerformanceContextMenu(resource), plot, args);
    }

    /// <summary>The menu of a resource and its graphs: the time shown and pausing first, how it is drawn in a submenu.</summary>
    private MenuFlyout PerformanceContextMenu(ResourceRow resource)
    {
        bool Current() => ResourceContextCurrent(resource);
        var menu = new MenuFlyout(); var display = new List<MenuFlyoutItemBase>();
        bool paused = model.Paused; uint refresh = model.Interval;
        menu.Items.Add(ContextItem(paused ? Loc.T("Pokračovat ve sběru") : Loc.T("Pozastavit sběr"), "context-performance-pause", pause.IsEnabled, () => {
            if (Current() && model.Paused == paused) InvokeContextButton(pause);
        }));
        var speed = new MenuFlyoutSubItem { Text = Loc.T("Rychlost obnovy"), IsEnabled = interval.IsEnabled };
        AutomationProperties.SetAutomationId(speed, "context-performance-refresh");
        foreach (uint value in RefreshIntervals) {
            var item = new ToggleMenuFlyoutItem { Text = IntervalText(value), IsChecked = refresh == value };
            AutomationProperties.SetAutomationId(item, "context-performance-refresh-" + value);
            item.Click += (_, _) => { if (Current()) SetRefreshInterval(value); };
            speed.Items.Add(item);
        }
        var range = new MenuFlyoutSubItem { Text = Loc.T("Časové okno") };
        foreach (int seconds in HistoryRange.Seconds) {
            var item = new ToggleMenuFlyoutItem { Text = HistoryRange.Name(seconds), IsChecked = rangeSeconds == seconds };
            AutomationProperties.SetAutomationId(item, "context-performance-range-" + seconds);
            item.Click += (_, _) => { if (Current()) { rangeSeconds = seconds; RefreshPerformance(); } };
            range.Items.Add(item);
        }
        menu.Items.Add(range);
        if (resource.Kind == ResourceKind.Cpu) {
            var modes = new MenuFlyoutSubItem { Text = Loc.T("Zobrazení procesoru") };
            for (int index = 0; index < cpuButtons.Count; ++index) {
                int mode = index;
                var item = new ToggleMenuFlyoutItem { Text = cpuButtons[index].Content?.ToString() ?? "", IsChecked = cpuMode == index };
                AutomationProperties.SetAutomationId(item, "context-performance-cpu-" + mode);
                item.Click += (_, _) => { if (Current()) { cpuMode = mode; RefreshPerformance(); } };
                modes.Items.Add(item);
            }
            display.Add(modes);
            var kernel = new ToggleMenuFlyoutItem { Text = Loc.T("Zobrazit časy jádra"), IsChecked = showKernelTimes, IsEnabled = cpuMode == 0 };
            AutomationProperties.SetAutomationId(kernel, "context-performance-kernel");
            ToolTipService.SetToolTip(kernel, Loc.T("Druhá čára celkového grafu ukáže podíl času procesoru stráveného v jádře Windows."));
            kernel.Click += (_, _) => { if (Current()) { showKernelTimes = !showKernelTimes; RefreshPerformance(); } };
            display.Add(kernel);
        }
        if (scaleChoice.Visibility == Visibility.Visible) {
            bool automatic = scaleChoice.IsChecked == true;
            var scale = new ToggleMenuFlyoutItem { Text = Loc.T("Automatické měřítko"), IsChecked = automatic, IsEnabled = scaleChoice.IsEnabled };
            AutomationProperties.SetAutomationId(scale, "context-performance-scale");
            scale.Click += (_, _) => { if (Current() && scaleChoice.IsEnabled) SetPerformanceAutomaticScale(!automatic); };
            display.Add(scale);
        }
        var timeline = performanceTimeline.State;
        menu.Items.Add(ContextItem(Loc.T("Procesy ve vybraném čase…"), "context-performance-history", historicalProcessesButton.IsEnabled, () => {
            if (Current() && performanceTimeline.State == timeline) InvokeContextButton(historicalProcessesButton);
        }));
        if (timeline.CursorTimeNs is not null || timeline.RangeAnchorNs is not null)
            menu.Items.Add(ContextItem(Loc.T("Zrušit výběr času"), "context-performance-clear-time", true, () => {
                if (Current() && performanceTimeline.State == timeline) performanceTimeline.Clear();
            }));
        menu.Items.Add(new MenuFlyoutSeparator());
        var summary = new ToggleMenuFlyoutItem { Text = Loc.T("Souhrnné zobrazení"), IsChecked = compactView };
        AutomationProperties.SetAutomationId(summary, "context-performance-summary");
        summary.Click += (_, _) => SetCompactView(!compactView);
        display.Add(summary); display.Add(speed);
        if (compactView) AddMonitorItems(display);
        AddContextGroup(menu, Loc.T("Zobrazení"), "context-performance-display", display);
        menu.Items.Add(ContextItem(Loc.T("Kopírovat hodnoty"), "context-performance-copy", true, () => {
            if (!Current()) return;
            var text = new System.Text.StringBuilder(resourceTitle.Text).Append('\t').Append(resourceValue.Text);
            if (resourceUnit.Text.Length > 0) text.Append(' ').Append(resourceUnit.Text);
            foreach (var cell in performanceFactCells.OfType<StackPanel>())
                if (cell.Children is [TextBlock caption, TextBlock value]) text.Append("\r\n").Append(caption.Text).Append('\t').Append(value.Text);
            CopyText(text.ToString());
        }));
        menu.Items.Add(ContextItem(Loc.T("Sledování prostředků"), "context-performance-resmon", true, () => OpenSystemTool("resmon.exe", "")));
        return menu;
    }
}
