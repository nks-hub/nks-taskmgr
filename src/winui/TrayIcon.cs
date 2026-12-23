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
/// Like Task Manager, the icon is a small meter of the total CPU usage while a valid value is known.
/// </summary>
internal static unsafe partial class TrayIcon
{
    private const uint CallbackMessage = 0x8000 + 0x4E, NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10, NifShowTip = 0x80, NinSelect = 0x400, NinKeySelect = 0x401, ContextMenu = 0x7B;
    private const uint InfoWarning = 2, InfoError = 3, InfoRespectQuietTime = 0x80;
    private const nuint SubclassId = 0x4E4B5452;
    private const uint DarkOutline = 0xFFBFBFBF, DarkInside = 0xFF202020, DarkBar = 0xFF5FC35F, LightOutline = 0xFF5A5A5A, LightInside = 0xFFFFFFFF, LightBar = 0xFF1E8E1E;
    private static uint taskbarCreated;
    private static nint window, appIcon, cpuIcon;
    private static bool added;
    private static string tip = "NKS Task Manager", tipSent = "";
    // Whole percent the icon should show, -1 for the application icon; the worker draws it when it differs from cpuDrawn.
    private static int cpuWanted = -1, queued, levelWanted, shapedWanted;
    private static (int Percent, bool Light, int Size, AlertLevel Level, bool Shaped) cpuDrawn = (-1, false, 0, AlertLevel.Normal, false);
    // The notification waiting for the next update; it is dropped once sent or refused, so a late alert never appears.
    private static (string Title, string Text, bool Critical)? pendingInfo;
    // Serializes every Shell_NotifyIcon call with the icon swap, so Explorer never gets a handle that is being destroyed.
    private static readonly Lock gate = new();
    internal static Action? Restore, Exit, QuickPanel, ClickThroughOff;
    /// <summary>Asked when the menu opens: true while the summary window ignores the mouse, so the menu offers the way back.</summary>
    internal static Func<bool>? ClickThroughActive;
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
        if (appIcon == 0 && Environment.ProcessPath is { } path) { nint small = 0; if (ExtractIconEx(path, 0, null, &small, 1) > 0) appIcon = small; }
        if (taskbarCreated == 0) taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // An elevated window does not receive messages from the standard-rights Explorer unless it lets them through.
        if (taskbarCreated != 0) ChangeWindowMessageFilterEx(window, taskbarCreated, 1, 0);
        ChangeWindowMessageFilterEx(window, CallbackMessage, 1, 0);
        if (!SetWindowSubclass(window, &Procedure, SubclassId, 0)) return false;
        // Before Explorer runs the icon cannot be added; TaskbarCreated adds it once the taskbar exists.
        added = Add(); Shown = true;
        Queue();
        return true;
    }

    internal static void Hide()
    {
        if (!Shown) return;
        lock (gate) {
            var data = Data(0, "");
            if (added) Shell_NotifyIcon(NimDelete, &data);
            added = false;
            if (cpuIcon != 0) { DestroyIcon(cpuIcon); cpuIcon = 0; }
            cpuDrawn = (-1, false, 0, AlertLevel.Normal, false); Volatile.Write(ref cpuWanted, -1); pendingInfo = null;
        }
        RemoveWindowSubclass(window, &Procedure, SubclassId);
        Shown = false;
    }

    internal static bool Added => added;

    /// <summary>Tries again to add an icon the shell did not take, as it happens while Explorer is still starting after sign-in.</summary>
    internal static void Retry()
    {
        if (!Shown || added) return;
        added = Add();
        Queue();
    }

    /// <summary>
    /// Sets the tooltip and the total CPU percent the icon shows, -1 for the application icon. A state over a limit colours the meter
    /// and draws it even without a CPU value; <paramref name="shaped"/> adds side bars (one for high, two for critical) for high contrast.
    /// </summary>
    internal static void Update(string text, int cpu, AlertLevel level = AlertLevel.Normal, bool shaped = false)
    {
        if (text == tip && cpu == Volatile.Read(ref cpuWanted) && (int)level == Volatile.Read(ref levelWanted) && (shaped ? 1 : 0) == Volatile.Read(ref shapedWanted)) return;
        tip = text; Volatile.Write(ref cpuWanted, cpu); Volatile.Write(ref levelWanted, (int)level); Volatile.Write(ref shapedWanted, shaped ? 1 : 0);
        Queue();
    }

    /// <summary>True when the shell holds the icon, so a notification can be shown beside it.</summary>
    internal static bool CanNotify => Shown && added;

    /// <summary>Shows a Windows notification through the icon; it is sent with the next update and not kept if the shell refuses it.</summary>
    internal static void Notify(string title, string text, bool critical)
    {
        lock (gate) { if (!added) return; pendingInfo = (title, text, critical); }
        Queue();
    }

    /// <summary>The rectangle of the icon in screen pixels, for placing a window beside it; false when the shell does not tell.</summary>
    internal static bool TryGetIconRect(out Windows.Graphics.RectInt32 rect)
    {
        rect = default;
        if (!Shown || !added) return false;
        var identifier = new NotifyIconIdentifier { Size = (uint)sizeof(NotifyIconIdentifier), Window = window, Id = 1 };
        if (Shell_NotifyIconGetRect(&identifier, out var area) != 0 || area.Right <= area.Left || area.Bottom <= area.Top) return false;
        rect = new(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
        return true;
    }

    /// <summary>The position of the mouse as a one-pixel rectangle, the anchor when the shell does not give the icon.</summary>
    internal static Windows.Graphics.RectInt32 CursorAnchor() => GetCursorPos(out var point) ? new(point.X, point.Y, 1, 1) : new(0, 0, 1, 1);

    private static void Queue()
    {
        if (!added || Interlocked.Exchange(ref queued, 1) == 1) return;
        // NIM_MODIFY waits for Explorer; a busy shell must not stall the UI thread every second. The newest state wins.
        ThreadPool.QueueUserWorkItem(_ => { Volatile.Write(ref queued, 0); Send(); });
    }

    /// <summary>Sends what changed since the last call; the meter is redrawn only for a new whole percent, taskbar theme or icon size.</summary>
    private static void Send()
    {
        lock (gate) {
            if (!added) return;
            string text = tip;
            uint flags = text != tipSent ? NifTip | NifShowTip : 0;
            int percent = Volatile.Read(ref cpuWanted);
            var level = (AlertLevel)Volatile.Read(ref levelWanted); bool shaped = Volatile.Read(ref shapedWanted) != 0;
            bool meter = percent >= 0 || level != AlertLevel.Normal;
            (int Percent, bool Light, int Size, AlertLevel Level, bool Shaped) wanted = meter ? (Math.Max(percent, 0), LightTaskbar(), IconSize(), level, shaped) : (-1, false, 0, AlertLevel.Normal, false);
            nint previous = 0;
            if (wanted != cpuDrawn) {
                nint created = meter ? CreateMeterIcon(Meter(wanted.Size, wanted.Percent, wanted.Light, level, shaped), wanted.Size) : 0;
                // Without GDI resources the previous icon stays and the next update tries again.
                if (!meter || created != 0) { previous = cpuIcon; cpuIcon = created; cpuDrawn = wanted; flags |= NifIcon; }
            }
            var info = pendingInfo; pendingInfo = null;
            if (info is not null) flags |= NifInfo;
            if (flags == 0) return;
            var data = Data(flags, text);
            if (info is { } alert) {
                alert.Text.AsSpan(0, Math.Min(alert.Text.Length, 255)).CopyTo(new Span<char>(data.Info, 256));
                alert.Title.AsSpan(0, Math.Min(alert.Title.Length, 63)).CopyTo(new Span<char>(data.InfoTitle, 64));
                data.InfoFlags = (alert.Critical ? InfoError : InfoWarning) | InfoRespectQuietTime;
            }
            // A shell that timed out gets everything again with the next update.
            if (Shell_NotifyIcon(NimModify, &data)) tipSent = text;
            else { tipSent = ""; cpuDrawn = (-1, false, 0, AlertLevel.Normal, false); }
            // Explorer keeps its own copy of the icon, so the previous handle can go.
            if (previous != 0) DestroyIcon(previous);
        }
    }

    private static bool Add()
    {
        lock (gate) {
            var data = Data(NifMessage | NifIcon | NifTip | NifShowTip, tip);
            // TaskbarCreated also arrives when the icon survived (a scale change); adding it again fails, so it is updated instead.
            if (!Shell_NotifyIcon(NimAdd, &data) && !Shell_NotifyIcon(NimModify, &data)) return false;
            tipSent = tip;
            data.Version = 4;
            Shell_NotifyIcon(NimSetVersion, &data);
            return true;
        }
    }

    private static NotifyIconData Data(uint flags, string text)
    {
        var data = new NotifyIconData { Size = (uint)sizeof(NotifyIconData), Window = window, Id = 1, Flags = flags, Callback = CallbackMessage, Icon = cpuIcon != 0 ? cpuIcon : appIcon };
        text.AsSpan(0, Math.Min(text.Length, 127)).CopyTo(new Span<char>(data.Tip, 128));
        return data;
    }

    /// <summary>The taskbar colours follow SystemUsesLightTheme, not the app theme; a missing value means the dark taskbar.</summary>
    private static bool LightTaskbar()
    {
        try {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>Small icon size at the taskbar's DPI, 16 pixels at 100 %.</summary>
    private static int IconSize()
    {
        nint taskbar = FindWindow("Shell_TrayWnd", null);
        uint dpi = taskbar != 0 ? GetDpiForWindow(taskbar) : 0;
        return Math.Clamp(GetSystemMetricsForDpi(49, dpi != 0 ? dpi : GetDpiForSystem()), 16, 64);
    }

    /// <summary>The colour of the frame and the bar for a state over a limit; amber for high, red for critical, darker on a light taskbar.</summary>
    internal static uint AlertColor(bool light, AlertLevel level) => level == AlertLevel.Critical ? light ? 0xFFC42B1C : 0xFFF0605A : light ? 0xFFB26A00 : 0xFFF2B93B;

    /// <summary>
    /// Top-down BGRA pixels of a framed vertical bar filled from the bottom to <paramref name="percent"/>; the sides stay transparent.
    /// A <paramref name="level"/> over a limit paints the frame and the bar in its colour. With <paramref name="shaped"/> the transparent
    /// sides carry a bar at the right edge for high and at both edges for critical, so the state shows without the colour.
    /// </summary>
    internal static uint[] Meter(int size, int percent, bool light, AlertLevel level = AlertLevel.Normal, bool shaped = false)
    {
        var pixels = new uint[size * size];
        int line = Math.Max(1, size / 16), left = size * 3 / 16, right = size - left;
        int inner = size - 2 * line, filled = percent <= 0 ? 0 : Math.Max(1, (int)Math.Round(inner * Math.Min(percent, 100) / 100d));
        uint outline = light ? LightOutline : DarkOutline, bar = light ? LightBar : DarkBar, inside = light ? LightInside : DarkInside;
        if (level != AlertLevel.Normal) outline = bar = AlertColor(light, level);
        for (int y = 0; y < size; ++y)
            for (int x = left; x < right; ++x)
                pixels[y * size + x] = x < left + line || x >= right - line || y < line || y >= size - line ? outline : y >= size - line - filled ? bar : inside;
        if (shaped && level != AlertLevel.Normal)
            for (int y = 0; y < size; ++y) {
                for (int x = size - line; x < size; ++x) pixels[y * size + x] = outline;
                if (level == AlertLevel.Critical) for (int x = 0; x < line; ++x) pixels[y * size + x] = outline;
            }
        return pixels;
    }

    /// <summary>Creates an alpha icon from <see cref="Meter"/> pixels; the caller destroys it. Returns zero when GDI fails.</summary>
    internal static nint CreateMeterIcon(uint[] pixels, int size)
    {
        var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        void* bits;
        nint color = CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0) return 0;
        // With a 32-bit colour bitmap the alpha channel decides; the mask is still required and stays all zero.
        var maskBits = new byte[(size + 15) / 16 * 2 * size];
        nint mask;
        fixed (byte* zero = maskBits) mask = CreateBitmap(size, size, 1, 1, zero);
        try {
            if (mask == 0) return 0;
            pixels.AsSpan(0, size * size).CopyTo(new Span<uint>(bits, size * size));
            var info = new IconInfo { Icon = 1, Mask = mask, Color = color };
            return CreateIconIndirect(&info);
        } finally {
            DeleteObject(color);
            if (mask != 0) DeleteObject(mask);
        }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static int Count(uint[] pixels, uint color) => pixels.Count(pixel => pixel == color);
        // At 16 px the frame spans columns 3 to 12, so the bar is 8 px wide and up to 14 px high.
        Require(Count(Meter(16, 0, false), DarkBar) == 0 && Count(Meter(16, 100, false), DarkBar) == 8 * 14 && Count(Meter(16, 100, false), DarkInside) == 0
            && Count(Meter(16, 50, true), LightBar) == 8 * 7 && Count(Meter(16, 50, true), LightInside) == 8 * 7 && Count(Meter(16, 50, true), DarkBar) == 0
            && Count(Meter(32, 1, false), DarkBar) == 16 && Count(Meter(16, 250, false), DarkBar) == 8 * 14,
            "The tray meter did not fill its frame by the CPU percent.");
        var half = Meter(16, 50, false);
        Require(half[0] == 0 && half[15] == 0 && half[3] == DarkOutline && half[15 * 16 + 12] == DarkOutline && half[14 * 16 + 4] == DarkBar && half[16 + 4] == DarkInside,
            "The tray meter frame or its transparent sides moved.");
        nint process = GetCurrentProcess();
        int gdi = (int)GetGuiResources(process, 0), user = (int)GetGuiResources(process, 1);
        for (int i = 0; i < 300; ++i) {
            int size = 16 + i % 3 * 8;
            nint icon = CreateMeterIcon(Meter(size, i % 101, i % 2 == 0), size);
            Require(icon != 0, "A tray meter icon could not be created.");
            DestroyIcon(icon);
        }
        Require((int)GetGuiResources(process, 0) - gdi < 20 && (int)GetGuiResources(process, 1) - user < 20, "Tray meter icons leaked GDI or USER objects.");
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
        if (taskbarCreated != 0 && message == taskbarCreated && Shown) { added = Add(); Queue(); }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private static void Menu(nint hwnd)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try {
            AppendMenu(menu, 0, 1, Loc.T("Obnovit okno"));
            AppendMenu(menu, 0, 3, Loc.T("Rychlý přehled"));
            if (ClickThroughActive?.Invoke() == true) AppendMenu(menu, 0, 4, Loc.T("Souhrnné okno znovu reaguje na myš"));
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 2, Loc.T("Ukončit"));
            GetCursorPos(out var point);
            // Without the foreground the menu would not close when the user clicks elsewhere.
            SetForegroundWindow(hwnd);
            int choice = TrackPopupMenuEx(menu, 0x0100 | 0x0080 | 0x0020 | 0x0002, point.X, point.Y, hwnd, 0);
            if (choice == 1) Restore?.Invoke();
            else if (choice == 2) Exit?.Invoke();
            else if (choice == 3) QuickPanel?.Invoke();
            else if (choice == 4) ClickThroughOff?.Invoke();
        } finally { DestroyMenu(menu); }
    }

    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Area { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int Icon;
        public uint HotspotX, HotspotY;
        public nint Mask, Color;
    }

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, BitmapHeader* info, uint usage, void** bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateBitmap(int width, int height, uint planes, uint bitCount, void* bits);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint handle);
    [LibraryImport("user32.dll")]
    private static partial nint CreateIconIndirect(IconInfo* info);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string? className, string? title);
    [LibraryImport("user32.dll")]
    private static partial uint GetGuiResources(nint process, uint flags);
    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint status);
    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIcon(uint message, NotifyIconData* data);
    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconGetRect(NotifyIconIdentifier* identifier, out Area rect);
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
    // The icon exists while minimizing or closing hides into it, and for the whole run after a hidden start.
    private bool closeToTray, trayForRun;
    // After a hidden start the window has not been shown yet; a saved maximized state waits for the first show.
    private bool hiddenStart, maximizeOnReveal;
    private bool quitting;

    /// <summary>Hides a minimized window into the notification area icon or stops doing so.</summary>
    private void SetTrayEnabled(bool enabled)
    {
        trayEnabled = enabled;
        if (!SyncTrayIcon() && enabled) { trayEnabled = false; Note(Loc.T("Ikonu v oznamovací oblasti se nepodařilo přidat.")); }
    }

    /// <summary>Makes the close button hide the window into the notification area icon, or close the application again.</summary>
    private void SetCloseToTray(bool enabled)
    {
        closeToTray = enabled;
        if (!SyncTrayIcon() && enabled) { closeToTray = false; Note(Loc.T("Ikonu v oznamovací oblasti se nepodařilo přidat.")); }
    }

    /// <summary>
    /// Shows the icon while something needs it and removes it otherwise; removing it brings a hidden window back.
    /// Returns false when a wanted icon could not be set up.
    /// </summary>
    private bool SyncTrayIcon()
    {
        if (trayEnabled || closeToTray || trayForRun || thresholds.Notify || MonitorNeedsIcon) {
            // The window procedure only queues the work; an exception there would end the process without a trace.
            TrayIcon.Restore = () => DispatcherQueue.TryEnqueue(() => RestoreFromTray());
            TrayIcon.Exit = () => DispatcherQueue.TryEnqueue(() => Quit());
            TrayIcon.QuickPanel = () => DispatcherQueue.TryEnqueue(() => OpenQuickPanel());
            TrayIcon.ClickThroughOff = () => DispatcherQueue.TryEnqueue(() => SetMonitorClickThrough(false));
            TrayIcon.ClickThroughActive = () => compactView && monitorSettings.ClickThrough;
            return TrayIcon.Show(windowHandle);
        }
        TrayIcon.Hide();
        if (!AppWindow.IsVisible) RestoreFromTray();
        return true;
    }

    /// <summary>True while the icon sits in the notification area, so a hidden window stays within reach.</summary>
    private bool TrayReachable => TrayIcon.Shown && TrayIcon.Added && FindWindow("Shell_TrayWnd", null) != 0;

    private void RestoreFromTray()
    {
        // The first show after a hidden start is the activation a normal start performs.
        if (!hiddenStart) AppWindow.Show();
        if (windowPresenter.State == OverlappedPresenterState.Minimized) windowPresenter.Restore();
        Activate();
        ActivateExisting();
    }

    /// <summary>Minimizes the window and takes it off the taskbar; the caller checked <see cref="TrayReachable"/>.</summary>
    private void HideToTray()
    {
        // Nothing else saves the session of an application that stays in the background until Windows shuts down.
        SaveSession();
        // Minimized first, so the windows it owns hide with it and everything that rests while minimized rests now.
        windowPresenter.Minimize();
        AppWindow.Hide();
    }

    /// <summary>True when the close button only hides the window: the setting is on and the icon is there to bring it back.</summary>
    private bool KeepRunningOnClose() => closeToTray && !quitting && TrayReachable;

    /// <summary>Closes the window for good, whatever the close button is set to do.</summary>
    private void Quit()
    {
        quitting = true;
        if (systemDialogsGone || !SystemDialogs.Any()) { Close(); return; }
        if (!systemDialogsClosing) { systemDialogsClosing = true; _ = CloseAfterDialogsAsync(); }
    }

    private bool systemDialogsClosing, systemDialogsGone;

    /// <summary>Closes the window once the system dialogs of the application are cancelled; see <see cref="SystemDialogs"/>.</summary>
    private async Task CloseAfterDialogsAsync() { await SystemDialogs.CancelAsync(); systemDialogsGone = true; Close(); }

    /// <summary>
    /// Honors a hidden start: the window stays unshown and the icon is the way to it. Returns false when the icon cannot
    /// exist, so the caller shows the window and the application never runs out of reach.
    /// </summary>
    internal bool StartHidden()
    {
        if (LaunchArguments.Parse(LaunchArguments.Current).Hidden) {
            trayForRun = true;
            if (SyncTrayIcon()) {
                hiddenStart = true;
                if (!TrayReachable) AwaitTrayIcon();
                return true;
            }
            trayForRun = false;
        }
        ShowDeferredMaximize();
        return false;
    }

    /// <summary>
    /// Right after sign-in the shell may not take the icon yet. It is offered again for a while, and a window still without
    /// its icon then shows itself.
    /// </summary>
    private void AwaitTrayIcon()
    {
        int attempts = 0;
        var retry = DispatcherQueue.CreateTimer(); retry.Interval = TimeSpan.FromSeconds(1);
        retry.Tick += (_, _) => {
            if (mainClosed || !hiddenStart) { retry.Stop(); return; }
            TrayIcon.Retry();
            if (TrayReachable) { retry.Stop(); return; }
            if (++attempts < TrayIconAttempts) return;
            retry.Stop(); RestoreFromTray();
        };
        retry.Start();
    }

    private const int TrayIconAttempts = 15;

    /// <summary>Called by every path that shows the window; ends the hidden start and applies what waited for the first show.</summary>
    private void EndHiddenStart()
    {
        if (!hiddenStart) return;
        hiddenStart = false;
        ShowDeferredMaximize();
        PaceTimer();
        // Nobody saw the status bar while the shortcut failed to register.
        if (hotkeyProblem is { } problem) Note(problem);
    }

    private void ShowDeferredMaximize()
    {
        if (!maximizeOnReveal) return;
        maximizeOnReveal = false;
        // Maximizing before the first activation is lost when the window is shown, so it runs right after it.
        DispatcherQueue.TryEnqueue(() => windowPresenter.Maximize());
    }

    /// <summary>Called on every window change; a minimized window leaves the taskbar while the icon is on.</summary>
    private void HideWhenMinimized()
    {
        // Hiding inside AppWindow.Changed would re-enter it, so it runs right after.
        // Without an icon in the notification area (Explorer not running or the icon not added) the window would vanish entirely.
        if (trayEnabled && TrayIcon.Added && FindWindow("Shell_TrayWnd", null) != 0 && windowPresenter.State == OverlappedPresenterState.Minimized && AppWindow.IsVisible)
            DispatcherQueue.TryEnqueue(() => { if (trayEnabled && windowPresenter.State == OverlappedPresenterState.Minimized && AppWindow.IsVisible) { SaveSession(); AppWindow.Hide(); } });
    }

    private void UpdateTrayTip()
    {
        // Without the icon the limits still colour the reading of a device in Výkon.
        if (!TrayIcon.Shown) { FollowThresholds(); return; }
        var processor = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Cpu);
        string cpu = processor?.Summary ?? "";
        string memory = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Memory)?.Summary ?? "";
        int percent = processor is { Stale: false, Primary.State: SampleState.Valid } ? (int)Math.Round(Math.Clamp(processor.Primary.Value, 0, 100)) : -1;
        var alert = FollowThresholds();
        string state = alert is { } worst ? "\n" + ThresholdText.Tip(worst.Reading, worst.Level, worst.Value) : "";
        TrayIcon.Update(GraphUx.PausedTitle("NKS Task Manager", model.Paused, Loc.T("Pozastaveno")) + state + (cpu.Length > 0 ? "\n" + Loc.T("Procesor") + ": " + cpu : "") + (memory.Length > 0 ? "\n" + Loc.T("Paměť") + ": " + memory : ""),
            percent, alert?.Level ?? AlertLevel.Normal, Appearance.IsHighContrast);
        quickPanel?.Refresh(model, thresholdTracker);
    }

    /// <summary>
    /// The summary view keeps only the chart and values of the selected device in a small window, like Task Manager's summary view.
    /// Double-clicking the device name, Esc or the chart menu returns.
    /// </summary>
    private void SetCompactView(bool compact)
    {
        if (compactView == compact) return;
        ReleaseMonitorLock();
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
        ApplyMonitorMode();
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
