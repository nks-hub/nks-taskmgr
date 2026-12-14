using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Picks the process behind a window the user points at. A transparent topmost window covers the screen and takes the pointer
/// (cross cursor), a frame window outlines the window under it, a click picks it, Escape, the right button or a loss of
/// activation cancels. No global hook is installed. Windows of this process, hidden, minimized, cloaked and click-through windows
/// are never picked. Everything runs on the UI thread; the window procedures only note the decision and the dispatcher acts on it,
/// so a sleep or a suspension in the middle leaves nothing behind but the two windows, which the next message or the exit of the
/// process removes, and a failed start creates neither.
/// </summary>
internal static unsafe partial class WindowFinder
{
    /// <summary>One top-level window, from the topmost down, as the picker sees it.</summary>
    internal readonly record struct Candidate(nint Window, int Left, int Top, int Right, int Bottom, uint Pid, bool Visible, bool Minimized, bool Cloaked, bool PassThrough);

    /// <summary>The topmost window that can be picked at the point; null when there is none. <paramref name="zOrder"/> lists windows from the topmost down.</summary>
    internal static Candidate? Choose(ReadOnlySpan<Candidate> zOrder, int x, int y, uint ownPid)
    {
        foreach (var window in zOrder) {
            if (!window.Visible || window.Minimized || window.Cloaked || window.PassThrough || window.Pid == ownPid) continue;
            if (x >= window.Left && x < window.Right && y >= window.Top && y < window.Bottom) return window;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Spot { public int X, Y; }

    private const uint ExLayered = 0x80000, ExTopmost = 8, ExToolWindow = 0x80, ExNoActivate = 0x08000000, ExTransparent = 0x20, Popup = 0x80000000;
    private const int FrameWidth = 3, OwnWindowId = 0x4E4B53;
    private static readonly nint Topmost = -1;

    private static nint overlay, frame, brush, current;
    private static uint currentPid;
    private static bool ending, activated;
    private static DispatcherQueue? dispatcher;
    private static Action<uint, nint>? picked;
    private static Action? cancelled;
    private static readonly List<Candidate> scan = [];

    /// <summary>True from <see cref="Start"/> until the choice or the cancel was reported.</summary>
    internal static bool Active => overlay != 0;

    /// <summary>
    /// Starts the pick. <paramref name="onPick"/> gets the process ID and the window of the click, <paramref name="onCancel"/> is called
    /// when the user cancels; either one runs after the finder's windows are gone. False when the windows could not be created.
    /// </summary>
    internal static bool Start(DispatcherQueue queue, Action<uint, nint> onPick, Action onCancel)
    {
        if (Active) return false;
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0) return false;
        dispatcher = queue; picked = onPick; cancelled = onCancel; ending = false; activated = false; current = 0; currentPid = 0;
        nint instance = GetModuleHandle(0);
        overlay = CreateWindowEx(ExLayered | ExTopmost | ExToolWindow, "Static", "", Popup, left, top, width, height, 0, 0, instance, 0);
        frame = overlay == 0 ? 0 : CreateWindowEx(ExTopmost | ExToolWindow | ExNoActivate | ExTransparent, "Static", "", Popup, 0, 0, 1, 1, 0, 0, instance, 0);
        brush = CreateSolidBrush(Appearance.IsHighContrast ? GetSysColor(13) : 0x2B5AE0);
        if (overlay == 0 || frame == 0 || brush == 0 || !SetLayeredWindowAttributes(overlay, 0, 1, 2)
            || !SetWindowSubclass(overlay, &Procedure, (nuint)OwnWindowId, 0) || !SetWindowSubclass(frame, &Procedure, (nuint)OwnWindowId, 0)) {
            Teardown(); return false;
        }
        SetWindowPos(overlay, Topmost, left, top, width, height, 0x40);
        SetForegroundWindow(overlay); SetFocus(overlay); SetCapture(overlay);
        return true;
    }

    /// <summary>Ends a running pick without a result and reports it as cancelled; used when the application closes.</summary>
    internal static void Cancel()
    {
        if (!Active || ending) return;
        ending = true; Teardown();
        cancelled?.Invoke();
    }

    private static void Finish(bool pick)
    {
        if (ending) return;
        ending = true;
        uint pid = currentPid; nint window = current; var onPick = picked; var onCancel = cancelled;
        // The windows are destroyed after the procedure that asked for it has returned.
        dispatcher?.TryEnqueue(() => {
            Teardown();
            if (pick && window != 0 && pid != 0) onPick?.Invoke(pid, window); else onCancel?.Invoke();
        });
    }

    private static void Teardown()
    {
        ReleaseCapture();
        if (overlay != 0) { RemoveWindowSubclass(overlay, &Procedure, (nuint)OwnWindowId); DestroyWindow(overlay); }
        if (frame != 0) { RemoveWindowSubclass(frame, &Procedure, (nuint)OwnWindowId); DestroyWindow(frame); }
        if (brush != 0) DeleteObject(brush);
        overlay = frame = brush = current = 0; currentPid = 0;
    }

    /// <summary>Finds the window under the pointer and moves the frame onto it.</summary>
    private static void Track()
    {
        if (ending || !GetCursorPos(out var point)) return;
        scan.Clear();
        EnumWindows(&Collect, 0);
        var found = Choose(CollectionsMarshal.AsSpan(scan), point.X, point.Y, (uint)Environment.ProcessId);
        scan.Clear();
        if (found is not { } hit) {
            if (current != 0) { current = 0; currentPid = 0; ShowWindow(frame, 0); }
            return;
        }
        if (hit.Window == current && Same(hit)) return;
        current = hit.Window; currentPid = hit.Pid;
        int width = hit.Right - hit.Left + 2 * FrameWidth, height = hit.Bottom - hit.Top + 2 * FrameWidth;
        nint outer = CreateRectRgn(0, 0, width, height), inner = CreateRectRgn(FrameWidth, FrameWidth, Math.Max(FrameWidth, width - FrameWidth), Math.Max(FrameWidth, height - FrameWidth));
        CombineRgn(outer, outer, inner, 4); DeleteObject(inner);
        // The system owns the region once it is set; a refused one stays ours.
        if (SetWindowRgn(frame, outer, true) == 0) DeleteObject(outer);
        SetWindowPos(frame, Topmost, hit.Left - FrameWidth, hit.Top - FrameWidth, width, height, 0x10 | 0x40);
        frameBox = hit;
    }

    private static Candidate frameBox;
    private static bool Same(Candidate hit) => hit.Left == frameBox.Left && hit.Top == frameBox.Top && hit.Right == frameBox.Right && hit.Bottom == frameBox.Bottom;

    [UnmanagedCallersOnly]
    private static int Collect(nint window, nint parameter)
    {
        if (window == overlay || window == frame) return 1;
        bool visible = IsWindowVisible(window) != 0, minimized = IsIconic(window) != 0;
        if (!visible || minimized) { scan.Add(new(window, 0, 0, 0, 0, 0, visible, minimized, false, false)); return 1; }
        GetWindowThreadProcessId(window, out uint pid);
        uint cloaked = 0;
        DwmGetWindowAttribute(window, 14, out cloaked, 4);
        if (DwmGetWindowAttribute(window, 9, out Box box, (uint)sizeof(Box)) != 0 && !GetWindowRect(window, out box)) return 1;
        bool passThrough = ((nuint)GetWindowLongPtr(window, -20) & ExTransparent) != 0;
        scan.Add(new(window, box.Left, box.Top, box.Right, box.Bottom, pid, true, false, cloaked != 0, passThrough));
        return 1;
    }

    /// <summary>PAINTSTRUCT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintArea { public nint Dc; public int Erase; public Box Area; public int Restore, Update; public fixed byte Reserved[32]; }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        try {
            if (window == frame && frame != 0 || window == overlay && overlay != 0) {
                switch (message) {
                    case 0x14: // WM_ERASEBKGND
                        if (GetClientRect(window, out var area)) FillRect(wParam, in area, window == frame ? brush : GetStockObject(4));
                        return 1;
                    case 0xF when window == frame: // WM_PAINT; the static control would draw its own background over the frame
                        PaintArea paint;
                        nint dc = BeginPaint(window, &paint);
                        if (dc != 0 && GetClientRect(window, out var whole)) FillRect(dc, in whole, brush);
                        EndPaint(window, &paint);
                        return 0;
                    case 0x20 when window == overlay: // WM_SETCURSOR
                        SetCursor(LoadCursor(0, 32515));
                        return 1;
                    case 0x200 when window == overlay: Track(); return 0; // WM_MOUSEMOVE
                    case 0x201 when window == overlay: Track(); Finish(true); return 0; // WM_LBUTTONDOWN
                    case 0x204 or 0x207 when window == overlay: Finish(false); return 0; // WM_RBUTTONDOWN, WM_MBUTTONDOWN
                    case 0x100 when window == overlay && wParam == 0x1B: Finish(false); return 0; // WM_KEYDOWN, Escape
                    case 0x6 when window == overlay: // WM_ACTIVATE
                        if ((wParam & 0xFFFF) != 0) activated = true; else if (activated) Finish(false);
                        return 0;
                }
            }
        } catch (Exception) { Finish(false); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const uint own = 4242, other = 100;
        Candidate Win(int id, int left, int top, int right, int bottom, uint pid = other, bool visible = true, bool minimized = false, bool cloaked = false, bool pass = false)
            => new(id, left, top, right, bottom, pid, visible, minimized, cloaked, pass);
        Candidate[] stack = [Win(1, 10, 10, 60, 60), Win(2, 0, 0, 200, 200), Win(3, 0, 0, 1000, 800)];
        Require(Choose(stack, 20, 20, own) is { Window: 1 } && Choose(stack, 100, 100, own) is { Window: 2 } && Choose(stack, 500, 500, own) is { Window: 3 }
            && Choose(stack, 1000, 800, own) is null && Choose(stack, 60, 60, own) is { Window: 2 } && Choose(stack, -1, 5, own) is null, "The window under the pointer was not the topmost one that holds the point.");
        Candidate[] skipped = [Win(1, 0, 0, 500, 500, own), Win(2, 0, 0, 500, 500, visible: false), Win(3, 0, 0, 500, 500, minimized: true),
            Win(4, 0, 0, 500, 500, cloaked: true), Win(5, 0, 0, 500, 500, pass: true), Win(6, 0, 0, 500, 500), Win(7, 0, 0, 0, 0)];
        Require(Choose(skipped, 10, 10, own) is { Window: 6 } && Choose(skipped[..5], 10, 10, own) is null && Choose(ReadOnlySpan<Candidate>.Empty, 1, 1, own) is null,
            "A window of this process, a hidden, minimized, cloaked or click-through window was picked.");
        Require(!Active, "A check left the window finder running.");
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string? windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint window, int command);
    [LibraryImport("user32.dll")] private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [LibraryImport("gdi32.dll")] private static partial nint CreateRectRgn(int left, int top, int right, int bottom);
    [LibraryImport("gdi32.dll")] private static partial int CombineRgn(nint target, nint first, nint second, int mode);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint handle);
    [LibraryImport("gdi32.dll")] private static partial nint CreateSolidBrush(uint color);
    [LibraryImport("gdi32.dll")] private static partial nint GetStockObject(int index);
    [LibraryImport("user32.dll")] private static partial uint GetSysColor(int index);
    [LibraryImport("user32.dll")] private static partial nint BeginPaint(nint window, PaintArea* paint);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EndPaint(nint window, PaintArea* paint);
    [LibraryImport("user32.dll")] private static partial int FillRect(nint dc, in Box area, nint brush);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetClientRect(nint window, out Box area);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint window, out Box area);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Spot point);
    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")] private static partial nint LoadCursor(nint instance, nint name);
    [LibraryImport("user32.dll")] private static partial nint SetCursor(nint cursor);
    [LibraryImport("user32.dll")] private static partial nint SetCapture(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ReleaseCapture();
    [LibraryImport("user32.dll")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] private static partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint parameter);
    [LibraryImport("user32.dll")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32.dll")] private static partial int IsIconic(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint window, uint attribute, out Box value, uint size);
    [LibraryImport("dwmapi.dll")] private static partial int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")] private static partial nint GetModuleHandle(nint name);
    [LibraryImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id, nuint data);
    [LibraryImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id);
    [LibraryImport("comctl32.dll")] private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
