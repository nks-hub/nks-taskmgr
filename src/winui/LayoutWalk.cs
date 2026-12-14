using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private const int SmallWindowWidth = 760, SmallWindowHeight = 480, SmallSecondaryWidth = 720, SmallSecondaryHeight = 500;

    /// <summary>The width of the window when it opens, in DIPs: the sidebar, the page margins and the process columns.</summary>
    private int DefaultWindowWidth => (int)Math.Ceiling(sidebarWidth + 32 + processTable.Columns.MinimumWidth);

    /// <summary>
    /// <c>--check-layout=&lt;result file&gt;</c>: shows every view, the settings with each section scrolled into view and the
    /// windows, dialogs and menus that open without changing anything, at the smallest window size and at the default one, and
    /// audits the layout of each stop. The result file gets one line per finding and a last SUMMARY line; the process ends with
    /// code 1 when it holds an error. The window stores nothing, as in every QA launch (<see cref="SessionState.Enabled"/>).
    /// </summary>
    internal async void BeginLayoutWalk(string resultPath)
    {
        void Append(string line) => File.AppendAllText(resultPath, line + Environment.NewLine);
        var report = new LayoutReport(LayoutExceptions.Table, Loc.Language, Append);
        bool complete = false;
        try {
            File.WriteAllText(resultPath, "");
            if (!await WaitUntilAsync(() => model.Processes.Any(row => row.Key.Pid == Environment.ProcessId && CanReadDetails(row))
                && model.Resources.Count > 2 && selectedResource is not null && resourceList.ActualHeight > 0, 30000))
                throw new TimeoutException("The live data of the window did not arrive.");
            foreach (bool small in new[] { true, false }) {
                await ResizeForWalkAsync(small);
                await WalkViewsAsync(report, small ? "min" : "default", small);
            }
            complete = true;
        } catch (Exception error) {
            report.Fail("walk", "-", error.GetType().Name + ": " + error.Message);
        }
        try {
            if (App.LayoutUnhandledError is { } unhandled) report.Fail("walk", "-", "unhandled exception: " + unhandled);
            report.Finish(complete);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            Environment.ExitCode = 1;
        }
        if (report.Errors > 0) Environment.ExitCode = 1;
        RequestMainClose();
    }

    private async Task ResizeForWalkAsync(bool small)
    {
        if (small) AppWindow.ResizeDip(SmallWindowWidth, SmallWindowHeight); else AppWindow.ResizeDip(DefaultWindowWidth, 760);
        await SettleAsync(root, 500);
    }

    /// <summary>Waits for two rendered frames and for the data the next ticks bring, then lays the content out once more.</summary>
    private static async Task SettleAsync(FrameworkElement content, int milliseconds = 800)
    {
        await NextRenderedFrame(); await NextRenderedFrame(); content.UpdateLayout();
        await Task.Delay(milliseconds);
        await NextRenderedFrame(); content.UpdateLayout();
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> ready, int milliseconds)
    {
        long deadline = Environment.TickCount64 + milliseconds;
        while (!ready()) {
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    /// <summary>
    /// Audits what a stop shows and adds the findings to the report. A stop that cannot be reached or read is an error of the
    /// run, and the walk goes on with the next one.
    /// </summary>
    private async Task AuditAsync(LayoutReport report, string size, string name, FrameworkElement content, Func<Task>? prepare = null, bool picture = true, int settle = 800, Func<LayoutFinding?>? extra = null)
    {
        try {
            if (prepare is not null) await prepare();
            await SettleAsync(content, settle);
            var findings = LayoutAudit.Run(name, content);
            if (picture) await LayoutAudit.AddPictureAsync(findings, name, content);
            if (extra?.Invoke() is { } found) findings.Add(found);
            if (App.LayoutPictures is { } folder) {
                Directory.CreateDirectory(folder);
                await LayoutAudit.SavePictureAsync(Path.Combine(folder, size + "-" + name.Replace('/', '-') + ".png"), content);
            }
            report.Add(findings, size + ":" + LayoutAudit.SizeText(content));
        } catch (Exception error) {
            report.Fail(name, size, error.GetType().Name + ": " + error.Message);
        }
    }

    private Task AuditViewAsync(LayoutReport report, string size, string name, Action show, Func<bool>? ready = null, Func<LayoutFinding?>? extra = null) =>
        AuditAsync(report, size, name, root, async () => {
            show();
            if (ready is not null) await WaitUntilAsync(ready, 10000);
        }, extra: extra);

    /// <summary>In a window of the default size the processes and the facts of a device are on screen without scrolling.</summary>
    private LayoutFinding? PerformanceOverflow(string label, string name) => label == "default" && performanceDetailScroll.ScrollableHeight > 1
        ? new(name, "performance-detail-scroll", "ScrollViewer", "", FindingKind.Cut, string.Create(CultureInfo.InvariantCulture, $"{performanceDetailScroll.ScrollableHeight:0} px of the page need scrolling"))
        : null;

    private async Task WalkViewsAsync(LayoutReport report, string label, bool small)
    {
        foreach (var next in NavigationOrder) {
            switch (next) {
                case DesktopView.Processes:
                    foreach (var mode in new[] { ProcessMode.All, ProcessMode.Active, ProcessMode.Tree })
                        await AuditViewAsync(report, label, "processes/" + mode.ToString().ToLowerInvariant(), () => { ShowView(DesktopView.Processes); SelectProcessMode(mode); });
                    break;
                case DesktopView.Performance:
                    await WalkPerformanceAsync(report, label);
                    break;
                case DesktopView.AppHistory:
                    await AuditViewAsync(report, label, "apphistory/resources", () => { ShowView(DesktopView.AppHistory); ChooseHistoryPage(true); });
                    await AuditViewAsync(report, label, "apphistory/apps", () => ChooseHistoryPage(false));
                    ChooseHistoryPage(true);
                    break;
                case DesktopView.Services:
                    await AuditViewAsync(report, label, "services", () => ShowView(next), () => servicesModel is { Time: > 0 });
                    break;
                case DesktopView.Connections:
                    await AuditViewAsync(report, label, "connections", () => ShowView(next), () => connectionsList.Items.Count > 0);
                    break;
                case DesktopView.Hardware:
                    await AuditViewAsync(report, label, "hardware", () => ShowView(next), () => hardwareSections.Values.Any(section => section.RowCount > 0));
                    break;
                default:
                    await AuditViewAsync(report, label, LaunchArguments.ViewName(next), () => ShowView(next));
                    break;
            }
        }
        await WalkSettingsAsync(report, label);
        ShowView(DesktopView.Processes);
        await WalkMenusAndDialogsAsync(report, label);
        await WalkWindowsAsync(report, label, small);
        ShowView(DesktopView.Processes);
    }

    /// <summary>Selects every resource of the Performance view in turn, and the three modes of the processor.</summary>
    private async Task WalkPerformanceAsync(LayoutReport report, string label)
    {
        var counts = new Dictionary<ResourceKind, int>();
        var rows = model.ShownResources.ToArray();
        ShowView(DesktopView.Performance);
        foreach (var row in rows) {
            counts[row.Kind] = counts.GetValueOrDefault(row.Kind) + 1;
            string name = "performance/" + row.Kind.ToString().ToLowerInvariant() + "-" + counts[row.Kind].ToString(CultureInfo.InvariantCulture);
            if (row.Kind != ResourceKind.Cpu) {
                await AuditViewAsync(report, label, name, () => { ShowView(DesktopView.Performance); resourceList.SelectedItem = row; }, extra: () => PerformanceOverflow(label, name));
                if (row.Kind == ResourceKind.Memory) {
                    await AuditViewAsync(report, label, name + "/pinned", () => performanceTimeline.SetCursor(PerformanceNow - 10_000_000_000, true), extra: () => PerformanceOverflow(label, name + "/pinned"));
                    performanceTimeline.Clear();
                }
                continue;
            }
            for (int mode = 0; mode < 3; ++mode) {
                int chosen = mode;
                await AuditViewAsync(report, label, name + "/" + chosen.ToString(CultureInfo.InvariantCulture), () => {
                    ShowView(DesktopView.Performance); resourceList.SelectedItem = row; cpuMode = chosen; RefreshPerformance();
                }, extra: chosen == 1 ? null : () => PerformanceOverflow(label, name));
            }
            cpuMode = 0; RefreshPerformance();
        }
    }

    /// <summary>Opens the settings and scrolls each section to the top of the page, so every row is on screen once.</summary>
    private async Task WalkSettingsAsync(LayoutReport report, string label)
    {
        try {
            ShowSettings();
            await SettleAsync(root);
            foreach (var (panel, rows) in settingSections.ToArray()) {
                string key = rows.Count > 0 ? rows[0].Row.Section.Key : "section";
                await AuditAsync(report, label, "settings/" + key, root, () => {
                    double top = panel.TransformToVisual(settingsSections).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                    settingsScroll.ChangeView(null, top, null, true);
                    return Task.CompletedTask;
                });
            }
        } catch (Exception error) {
            report.Fail("settings", label, error.GetType().Name + ": " + error.Message);
        } finally {
            ShowView(DesktopView.Processes);
        }
    }

    private async Task WalkMenusAndDialogsAsync(LayoutReport report, string label)
    {
        ShowView(DesktopView.Processes); SelectProcessMode(ProcessMode.All);
        await WalkFlyoutAsync(report, label, "menu/settings", appearance);
        await WalkFlyoutAsync(report, label, "menu/columns", processColumnsButton);
        await WalkFlyoutAsync(report, label, "menu/interval", interval);
        await WalkDialogAsync(report, label, "dialog/shortcuts", () => ShowShortcutsAsync());
        await WalkDialogAsync(report, label, "dialog/run-task", () => RunNewTaskAsync());
    }

    /// <summary>Opens the flyout of a button, audits what it shows above the window and closes it again.</summary>
    private async Task WalkFlyoutAsync(LayoutReport report, string label, string name, Button owner)
    {
        var flyout = owner.Flyout;
        try {
            if (flyout is null || owner.Visibility != Visibility.Visible) throw new InvalidOperationException("The button has no flyout to open.");
            flyout.ShowAt(owner);
            if (!await WaitUntilAsync(() => flyout.IsOpen, 5000)) throw new TimeoutException("The flyout did not open.");
            await SettleAsync(root, 400);
            report.Add(LayoutAudit.Above(name, root, []), label + ":" + LayoutAudit.SizeText(root));
        } catch (Exception error) {
            report.Fail(name, label, error.GetType().Name + ": " + error.Message);
        } finally {
            try {
                if (flyout is { IsOpen: true }) flyout.Hide();
                await WaitUntilAsync(() => flyout is null || !flyout.IsOpen, 3000);
                await NextRenderedFrame();
            } catch (Exception error) when (error is TimeoutException or System.Runtime.InteropServices.COMException) {
                report.Fail(name, label, "The flyout did not close: " + error.Message);
            }
        }
    }

    /// <summary>Opens a dialog of the window, audits it and closes it with its close button; nothing it offers is confirmed.</summary>
    private async Task WalkDialogAsync(LayoutReport report, string label, string name, Func<Task> open)
    {
        Task? shown = null;
        try {
            shown = open();
            if (!await WaitUntilAsync(() => Appearance.OpenDialog is not null, 5000)) throw new TimeoutException("The dialog did not open.");
            await SettleAsync(root, 400);
            report.Add(LayoutAudit.Above(name, root, [Appearance.OpenDialog]), label + ":" + LayoutAudit.SizeText(root));
        } catch (Exception error) {
            report.Fail(name, label, error.GetType().Name + ": " + error.Message);
        } finally {
            try {
                Appearance.OpenDialog?.Hide();
                if (shown is not null) await shown.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => Appearance.OpenDialog is null, 3000);
            } catch (Exception error) when (error is TimeoutException or System.Runtime.InteropServices.COMException) {
                report.Fail(name, label, "The dialog did not close: " + error.Message);
            }
        }
    }

    /// <summary>
    /// Opens each secondary window that shows something without changing anything, audits it and closes it. At the small size
    /// the windows are set to 720 x 500 DIPs, the size the earlier checks of these windows already use, because they declare no minimum.
    /// </summary>
    private async Task WalkWindowsAsync(LayoutReport report, string label, bool small)
    {
        async Task Stop<T>(string name, Func<Task<T?>> open, Func<T, FrameworkElement> content, Func<bool> closed, Func<T, Task>? inner = null) where T : Window
        {
            T? window = null;
            try {
                window = await open() ?? throw new InvalidOperationException("The window did not open.");
                if (small) window.AppWindow.ResizeDip(SmallSecondaryWidth, SmallSecondaryHeight);
                if (inner is not null) await inner(window);
                else await AuditAsync(report, label, name, content(window), null, true, 1200);
            } catch (Exception error) {
                report.Fail(name, label, error.GetType().Name + ": " + error.Message);
            } finally {
                try {
                    window?.Close();
                    await WaitUntilAsync(closed, 5000);
                } catch (Exception error) when (error is TimeoutException or System.Runtime.InteropServices.COMException) {
                    report.Fail(name, label, "The window did not close: " + error.Message);
                }
            }
        }
        var own = model.Processes.FirstOrDefault(row => row.Key.Pid == Environment.ProcessId && CanReadDetails(row));
        await Stop("window/process-details", async () => own is null ? null : await OpenProcessDetailsAsync(own), details => details.LayoutRoot,
            () => processDetailsWindow is null,
            details => details.WalkLayoutAsync(mode => AuditAsync(report, label, "window/process-details/" + mode, details.LayoutRoot, null, true, 600)));
        // The other windows are opened through the buttons the user presses, so the walk follows the same paths.
        await Stop("window/object-search", () => Task.FromResult<GlobalObjectSearchView?>(OpenObjectSearch()), finder => finder.LayoutRoot, () => globalObjectSearch is null);
        await Stop("window/process-events", () => PressAsync(processEventsButton, () => processEventsWindow), events => events.LayoutRoot, () => processEventsWindow is null);
        await Stop("window/snapshot-comparison", () => PressAsync(compareSnapshots, () => snapshotComparison), comparison => comparison.Root, () => snapshotComparison is null);
    }

    /// <summary>Presses a toolbar button as the automation of the window does and returns the window it opened, or null.</summary>
    private static async Task<T?> PressAsync<T>(Button button, Func<T?> opened) where T : class
    {
        if (!button.IsEnabled) return null;
        new ButtonAutomationPeer(button).Invoke();
        await WaitUntilAsync(() => opened() is not null, 5000);
        return opened();
    }
}

internal sealed partial class ProcessDetailsView
{
    /// <summary>Walks the details window through its overview and its four lists, calling <paramref name="audit"/> at each stop.</summary>
    internal async Task WalkLayoutAsync(Func<string, Task> audit)
    {
        await WaitForDetailsAsync(() => activated && operation is null, "Initial details request");
        await audit("overview");
        foreach (var selected in new[] { ProcessDetailsCommand.Threads, ProcessDetailsCommand.Modules, ProcessDetailsCommand.Memory, ProcessDetailsCommand.Handles }) {
            await SelectModeAsync(selected);
            await WaitForDetailsAsync(() => operation is null && filterOperation is null, "Details mode request");
            await audit(selected.ToString().ToLowerInvariant());
        }
    }
}
