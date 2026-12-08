using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The notification area icon. While it is on, a minimized window hides into it; a click restores the window and the
/// context menu offers restore and exit. Explorer restarts recreate the icon through the TaskbarCreated message.
/// </summary>
internal static unsafe partial class TrayIcon
{
    private const uint CallbackMessage = 0x8000 + 0x4E, NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifShowTip = 0x80, NinSelect = 0x400, NinKeySelect = 0x401, ContextMenu = 0x7B;
    private const nuint SubclassId = 0x4E4B5452;
    private static uint taskbarCreated;
    private static nint window, icon;
    private static bool added;
    private static string tip = "NKS Task Manager";
    internal static Action? Restore, Exit;
    internal static bool Shown { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    internal static bool Show(nint owner)
    {
        if (Shown) return true;
        window = owner;
        if (icon == 0 && Environment.ProcessPath is { } path) { nint small = 0; if (ExtractIconEx(path, 0, null, &small, 1) > 0) icon = small; }
        if (taskbarCreated == 0) taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // An elevated window does not receive messages from the standard-rights Explorer unless it lets them through.
        if (taskbarCreated != 0) ChangeWindowMessageFilterEx(window, taskbarCreated, 1, 0);
        ChangeWindowMessageFilterEx(window, CallbackMessage, 1, 0);
        if (!SetWindowSubclass(window, &Procedure, SubclassId, 0)) return false;
        // Before Explorer runs the icon cannot be added; TaskbarCreated adds it once the taskbar exists.
        added = Add(); Shown = true;
        return true;
    }

    internal static void Hide()
    {
        if (!Shown) return;
        var data = Data(0);
        if (added) Shell_NotifyIcon(NimDelete, &data);
        RemoveWindowSubclass(window, &Procedure, SubclassId);
        Shown = added = false;
    }

    private static int tipQueued;
    internal static bool Added => added;

    internal static void SetTip(string text)
    {
        if (text == tip) return;
        tip = text;
        if (!added || Interlocked.Exchange(ref tipQueued, 1) == 1) return;
        // NIM_MODIFY waits for Explorer; a busy shell must not stall the UI thread every second. The newest text wins.
        ThreadPool.QueueUserWorkItem(_ => {
            Volatile.Write(ref tipQueued, 0);
            if (!added) return;
            var data = Data(NifTip | NifShowTip);
            Shell_NotifyIcon(NimModify, &data);
        });
    }

    private static bool Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        if (!Shell_NotifyIcon(NimAdd, &data)) return false;
        data.Version = 4;
        Shell_NotifyIcon(NimSetVersion, &data);
        return true;
    }

    private static NotifyIconData Data(uint flags)
    {
        var data = new NotifyIconData { Size = (uint)sizeof(NotifyIconData), Window = window, Id = 1, Flags = flags, Callback = CallbackMessage, Icon = icon };
        tip.AsSpan(0, Math.Min(tip.Length, 127)).CopyTo(new Span<char>(data.Tip, 128));
        return data;
    }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == CallbackMessage) {
            uint code = (uint)(lParam & 0xFFFF);
            if (code is NinSelect or NinKeySelect) Restore?.Invoke();
            else if (code == ContextMenu) Menu(hwnd);
            return 0;
        }
        // A restarted Explorer forgets every icon; it announces itself with TaskbarCreated.
        if (taskbarCreated != 0 && message == taskbarCreated && Shown) added = Add();
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private static void Menu(nint hwnd)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try {
            AppendMenu(menu, 0, 1, Loc.T("Obnovit okno"));
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 2, Loc.T("Ukončit"));
            GetCursorPos(out var point);
            // Without the foreground the menu would not close when the user clicks elsewhere.
            SetForegroundWindow(hwnd);
            int choice = TrackPopupMenuEx(menu, 0x0100 | 0x0080 | 0x0020 | 0x0002, point.X, point.Y, hwnd, 0);
            if (choice == 1) Restore?.Invoke();
            else if (choice == 2) Exit?.Invoke();
        } finally { DestroyMenu(menu); }
    }

    private struct Point { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint status);
    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIcon(uint message, NotifyIconData* data);
    [LibraryImport("shell32.dll", EntryPoint = "ExtractIconExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconEx(string file, int index, nint* large, nint* small, uint count);
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string name);
    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id, nuint data);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id);
    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}

public sealed partial class MainWindow
{
    private bool trayEnabled, compactView, compactRestoreMaximized;
    private Windows.Graphics.RectInt32? compactRestoreBounds;

    /// <summary>Turns the notification area icon on or off; off brings a hidden window back.</summary>
    private void SetTrayEnabled(bool enabled)
    {
        trayEnabled = enabled;
        if (enabled) {
            // The window procedure only queues the work; an exception there would end the process without a trace.
            TrayIcon.Restore = () => DispatcherQueue.TryEnqueue(() => RestoreFromTray());
            TrayIcon.Exit = () => DispatcherQueue.TryEnqueue(() => Close());
            if (!TrayIcon.Show(windowHandle)) { trayEnabled = false; Note(Loc.T("Ikonu v oznamovací oblasti se nepodařilo přidat.")); }
        } else {
            TrayIcon.Hide();
            if (!AppWindow.IsVisible) RestoreFromTray();
        }
    }

    private void RestoreFromTray()
    {
        AppWindow.Show();
        if (windowPresenter.State == OverlappedPresenterState.Minimized) windowPresenter.Restore();
        Activate();
        ActivateExisting();
    }

    /// <summary>Called on every window change; a minimized window leaves the taskbar while the icon is on.</summary>
    private void HideWhenMinimized()
    {
        // Hiding inside AppWindow.Changed would re-enter it, so it runs right after.
        // Without an icon in the notification area (Explorer not running or the icon not added) the window would vanish entirely.
        if (trayEnabled && TrayIcon.Added && FindWindow("Shell_TrayWnd", null) != 0 && windowPresenter.State == OverlappedPresenterState.Minimized && AppWindow.IsVisible)
            DispatcherQueue.TryEnqueue(() => { if (trayEnabled && windowPresenter.State == OverlappedPresenterState.Minimized) AppWindow.Hide(); });
    }

    private void UpdateTrayTip()
    {
        if (!trayEnabled) return;
        string cpu = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Cpu)?.Summary ?? "";
        string memory = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Memory)?.Summary ?? "";
        TrayIcon.SetTip("NKS Task Manager" + (cpu.Length > 0 ? "\n" + Loc.T("Procesor") + ": " + cpu : "") + (memory.Length > 0 ? "\n" + Loc.T("Paměť") + ": " + memory : ""));
    }

    /// <summary>
    /// The summary view keeps only the chart and values of the selected device in a small window, like Task Manager's summary view.
    /// Double-clicking the device name, Esc or the chart menu returns.
    /// </summary>
    private void SetCompactView(bool compact)
    {
        if (compactView == compact) return;
        compactView = compact;
        if (compact) {
            compactRestoreMaximized = windowPresenter.State == OverlappedPresenterState.Maximized;
            if (compactRestoreMaximized) windowPresenter.Restore();
            compactRestoreBounds = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            if (view != DesktopView.Performance) ShowView(true);
        }
        var visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        sidebar.Visibility = shellHeader.Visibility = statusBar.Visibility = performanceInventory.Visibility = visibility;
        root.RowDefinitions[1].Height = new GridLength(compact ? 0 : 36);
        root.RowDefinitions[3].Height = new GridLength(compact ? 0 : 22);
        double scale = AppWindow.DpiScale();
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        windowPresenter.PreferredMinimumWidth = Math.Min((int)Math.Round((compact ? 320 : 760) * scale), area.Width);
        windowPresenter.PreferredMinimumHeight = Math.Min((int)Math.Round((compact ? 240 : 480) * scale), area.Height);
        if (compact) AppWindow.ResizeDip(560, 380);
        else {
            if (compactRestoreBounds is { } bounds) AppWindow.MoveAndResize(bounds);
            if (compactRestoreMaximized) windowPresenter.Maximize();
            compactRestoreBounds = null;
        }
        Resize();
        ToolTipService.SetToolTip(performanceHeading, compact ? Loc.T("Souhrnné zobrazení: dvojklik na název zařízení nebo Esc vrátí celé okno.") : null);
    }

    private void ConfigureTray(MenuFlyout menu)
    {
        var tray = new ToggleMenuFlyoutItem { Text = Loc.T("Při minimalizaci skrýt do oznamovací oblasti") };
        AutomationProperties.SetAutomationId(tray, "tray");
        tray.Click += (_, _) => SetTrayEnabled(tray.IsChecked);
        menu.Opening += (_, _) => tray.IsChecked = trayEnabled;
        menu.Items.Add(tray);
        performanceHeading.DoubleTapped += (_, args) => { SetCompactView(!compactView); args.Handled = true; };
        Closed += (_, _) => TrayIcon.Hide();
    }
}
