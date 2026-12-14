using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The summary window as a monitor on the desktop: opacity, a locked position, mouse click-through and the reading it shows. The
/// settings are kept in the session and apply while the summary view is open; the window returns to normal when it ends.
/// </summary>
public sealed partial class MainWindow
{
    private const string SessionMonitor = "monitor", SessionMonitorOn = "monitoron", SessionMonitorWindow = "monitorwindow";
    private MonitorSettings monitorSettings = MonitorSettings.Default;
    // The summary view was open when the session was saved; the next start opens it again.
    private bool monitorWanted;
    private RectInt32? monitorBounds;
    // Click-through made the icon necessary; the flag tells when it is let go.
    private bool monitorIconHeld;

    /// <summary>True while click-through is in force: the window cannot be reached by the mouse, so the notification area icon is the way back.</summary>
    private bool MonitorNeedsIcon => compactView && monitorSettings.ClickThrough;

    private void RegisterMonitorSettings()
    {
        settings.Add(new ChoiceSetting("monitor-opacity", SettingSection.Window, Loc.T("Neprůhlednost souhrnného okna"), Loc.T("Platí v souhrnném zobrazení."),
            [.. MonitorSettings.Opacities.Select(percent => new SettingOption(percent.ToString(CultureInfo.InvariantCulture), Display.Number(percent, " %", 0)))],
            () => monitorSettings.Opacity.ToString(CultureInfo.InvariantCulture), id => SetMonitorOpacity(int.Parse(id, CultureInfo.InvariantCulture)), "100"));
        settings.Add(new ToggleSetting("monitor-lock", SettingSection.Window, Loc.T("Zamknout polohu souhrnného okna"), Loc.T("Okno nejde přesunout, dokud zámek nevypnete."),
            () => monitorSettings.Locked, on => SetMonitorLocked(on)));
        settings.Add(new ToggleSetting("monitor-click-through", SettingSection.Window, Loc.T("Souhrnné okno propouští klepnutí myší"),
            Loc.T("Myš klepne do toho, co je pod oknem; zpět vrátí nabídka ikony u hodin."), () => monitorSettings.ClickThrough, on => SetMonitorClickThrough(on)));
    }

    private void RestoreMonitor(Dictionary<string, string> saved)
    {
        monitorSettings = MonitorSettings.Parse(saved.GetValueOrDefault(SessionMonitor));
        monitorWanted = saved.GetValueOrDefault(SessionMonitorOn) == "1";
        if (SessionState.Numbers(saved.GetValueOrDefault(SessionMonitorWindow)) is [int x, int y, int width, int height] && width >= 200 && height >= 150 && width <= 20000 && height <= 20000)
            monitorBounds = new RectInt32(x, y, width, height);
    }

    private void SaveMonitor(Dictionary<string, string> values)
    {
        values[SessionMonitor] = monitorSettings.Text; values[SessionMonitorOn] = compactView ? "1" : "0";
        if (monitorBounds is { } bounds) values[SessionMonitorWindow] = FormattableString.Invariant($"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}");
    }

    /// <summary>Opens the summary view again at its last place when the last session ended in it; an explicit view in the launch arguments wins.</summary>
    private void StartMonitor()
    {
        if (!monitorWanted || hiddenStart || LaunchArguments.Parse(LaunchArguments.Current).View is not null) return;
        var saved = monitorBounds;
        DispatcherQueue.TryEnqueue(() => {
            if (compactView || quitting) return;
            SetCompactView(true);
            if (saved is not { } bounds || DisplayArea.GetFromRect(bounds, DisplayAreaFallback.None) is not { } display) return;
            var area = display.WorkArea;
            int width = Math.Min(bounds.Width, area.Width), height = Math.Min(bounds.Height, area.Height);
            AppWindow.MoveAndResize(new RectInt32(Math.Clamp(bounds.X, area.X, area.X + area.Width - width), Math.Clamp(bounds.Y, area.Y, area.Y + area.Height - height), width, height));
        });
    }

    /// <summary>The window may move again; the caller is about to move or resize it itself.</summary>
    private static void ReleaseMonitorLock() => DesktopMonitor.Locked = false;

    /// <summary>
    /// Puts the window styles of the monitor in force while the summary view is open and takes them away when it ends. Click-through
    /// needs the icon in the notification area as the way back; without it the window stays clickable and the status bar says so.
    /// </summary>
    private void ApplyMonitorMode()
    {
        DesktopMonitor.Install(windowHandle);
        if (compactView && monitorSettings.ClickThrough) {
            monitorIconHeld = true; SyncTrayIcon();
            if (!TrayReachable) { monitorSettings = monitorSettings with { ClickThrough = false }; Note(Loc.T("Ikona u hodin chybí, okno proto klepnutí dál přijímá.")); }
        }
        DesktopMonitor.Apply(windowHandle, compactView, monitorSettings);
        TrayIcon.ClickThroughActive = () => compactView && monitorSettings.ClickThrough;
        // The icon that only click-through kept is not needed once the summary view ends or click-through is off.
        if (!MonitorNeedsIcon && monitorIconHeld) { monitorIconHeld = false; SyncTrayIcon(); }
    }

    private void SetMonitorOpacity(int percent)
    {
        monitorSettings = monitorSettings with { Opacity = MonitorSettings.Snap(percent) };
        if (compactView) ApplyMonitorMode();
    }

    private void SetMonitorLocked(bool on)
    {
        monitorSettings = monitorSettings with { Locked = on };
        if (compactView) ApplyMonitorMode();
    }

    private void SetMonitorClickThrough(bool on)
    {
        monitorSettings = monitorSettings with { ClickThrough = on };
        if (compactView) ApplyMonitorMode();
    }

    /// <summary>Adds the monitor choices to the display group of the chart menu; the summary window has no other place to change them.</summary>
    private void AddMonitorItems(List<MenuFlyoutItemBase> items)
    {
        var opacity = new MenuFlyoutSubItem { Text = Loc.T("Neprůhlednost okna") };
        AutomationProperties.SetAutomationId(opacity, "context-monitor-opacity");
        foreach (int percent in MonitorSettings.Opacities) {
            var item = new RadioMenuFlyoutItem { Text = Display.Number(percent, " %", 0), GroupName = "monitor-opacity", IsChecked = monitorSettings.Opacity == percent };
            AutomationProperties.SetAutomationId(item, "context-monitor-opacity-" + percent.ToString(CultureInfo.InvariantCulture));
            item.Click += (_, _) => SetMonitorOpacity(percent);
            opacity.Items.Add(item);
        }
        var locked = new ToggleMenuFlyoutItem { Text = Loc.T("Zamknout polohu okna"), IsChecked = monitorSettings.Locked };
        AutomationProperties.SetAutomationId(locked, "context-monitor-lock");
        locked.Click += (_, _) => SetMonitorLocked(!monitorSettings.Locked);
        var through = new ToggleMenuFlyoutItem { Text = Loc.T("Propouštět klepnutí myší"), IsChecked = monitorSettings.ClickThrough };
        AutomationProperties.SetAutomationId(through, "context-monitor-click-through");
        ToolTipService.SetToolTip(through, Loc.T("Zpět vrátí příkaz v nabídce ikony u hodin."));
        through.Click += (_, _) => SetMonitorClickThrough(!monitorSettings.ClickThrough);
        var readings = new MenuFlyoutSubItem { Text = Loc.T("Zobrazený údaj") };
        AutomationProperties.SetAutomationId(readings, "context-monitor-reading");
        foreach (var row in model.ShownResources) {
            var shown = row;
            var item = new RadioMenuFlyoutItem { Text = shown.Title, GroupName = "monitor-reading", IsChecked = ReferenceEquals(shown, selectedResource) };
            item.Click += (_, _) => { if (model.ShownResources.Contains(shown)) resourceList.SelectedItem = shown; };
            readings.Items.Add(item);
        }
        items.Add(new MenuFlyoutSeparator()); items.Add(opacity); items.Add(locked); items.Add(through);
        if (readings.Items.Count > 0) items.Add(readings);
    }
}
