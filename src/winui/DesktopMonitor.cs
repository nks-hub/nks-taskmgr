using System.Globalization;
using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

/// <summary>
/// How the summary window behaves as a monitor on the desktop: its opacity in percent, whether its position is locked and whether the
/// mouse passes through it. The session keeps them as "opacity,locked,clickthrough", for example "85,1,0"; a damaged value gives the defaults.
/// </summary>
internal readonly record struct MonitorSettings(int Opacity, bool Locked, bool ClickThrough)
{
    /// <summary>The opacities the menu and the settings page offer; a saved value in between snaps to the nearest one.</summary>
    internal static readonly int[] Opacities = [100, 85, 70, 55, 40];
    internal const int LowestSaved = 30;
    internal static MonitorSettings Default => new(100, false, false);

    internal static MonitorSettings Parse(string? text)
    {
        if (text?.Split(',') is not [var opacity, var locked and ("0" or "1"), var through and ("0" or "1")]
            || !int.TryParse(opacity, NumberStyles.None, CultureInfo.InvariantCulture, out int percent) || percent is < LowestSaved or > 100) return Default;
        return new(Snap(percent), locked == "1", through == "1");
    }

    internal static int Snap(int percent)
    {
        int best = Opacities[0];
        foreach (int choice in Opacities) if (Math.Abs(choice - percent) < Math.Abs(best - percent)) best = choice;
        return best;
    }

    internal string Text => FormattableString.Invariant($"{Opacity},{(Locked ? 1 : 0)},{(ClickThrough ? 1 : 0)}");
    internal byte Alpha => (byte)(Math.Clamp(Opacity, 0, 100) * 255 / 100);
}

/// <summary>
/// The window styles behind the desktop monitor. Opacity and click-through need a layered window, so the style is set only while the
/// summary view is open and removed when it ends. The position lock is a window procedure on the main window: while it is on, the
/// caption does not start a move, the Move command is swallowed and a position change that is not a minimize, maximize or restore keeps
/// the position. Whoever moves the window itself clears <see cref="Locked"/> first.
/// </summary>
internal static unsafe partial class DesktopMonitor
{
    private const nuint SubclassId = 0x4E4B4D4E;
    private const int ExStyle = -20;
    private const long Layered = 0x80000, Transparent = 0x20;
    private const uint NoMove = 0x2, StateChanged = 0x8000, LayeredAlpha = 0x2;
    private static bool installed;
    private static volatile bool locked;

    /// <summary>True while the window must keep its position.</summary>
    internal static bool Locked { get => locked; set => locked = value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    /// <summary>Hooks the window procedure once; the hook does nothing while <see cref="Locked"/> is off.</summary>
    internal static void Install(nint window)
    {
        if (installed || window == 0) return;
        installed = SetWindowSubclass(window, &Procedure, SubclassId, 0);
    }

    /// <summary>Applies the opacity and the click-through to the window, or takes both away when the monitor is not active.</summary>
    internal static void Apply(nint window, bool active, MonitorSettings settings)
    {
        if (window == 0) return;
        long style = GetWindowLongPtr(window, ExStyle), wanted = style & ~(Layered | Transparent);
        if (active && (settings.Opacity < 100 || settings.ClickThrough)) wanted |= Layered;
        if (active && settings.ClickThrough) wanted |= Transparent;
        if (wanted != style) SetWindowLongPtr(window, ExStyle, wanted);
        if ((wanted & Layered) != 0) SetLayeredWindowAttributes(window, 0, settings.Alpha, LayeredAlpha);
        locked = active && settings.Locked;
    }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (locked) {
            switch (message) {
                // WM_NCHITTEST: the caption would start a move; the client area does nothing.
                case 0x0084: { nint hit = DefSubclassProc(window, message, wParam, lParam); return hit == 2 ? 1 : hit; }
                // WM_SYSCOMMAND with SC_MOVE, from the system menu or Alt+Space.
                case 0x0112 when ((uint)wParam & 0xFFF0) == 0xF010: return 0;
                // WM_WINDOWPOSCHANGING
                case 0x0046: {
                    var position = (WindowPos*)lParam;
                    if (position != null && (position->Flags & StateChanged) == 0 && !IsIconic(window)) position->Flags |= NoMove;
                    break;
                }
            }
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(MonitorSettings.Parse(null) == MonitorSettings.Default && MonitorSettings.Parse("85,1,0") == new MonitorSettings(85, true, false)
            && MonitorSettings.Parse("100,0,1") == new MonitorSettings(100, false, true) && MonitorSettings.Parse("86,0,0").Opacity == 85
            && MonitorSettings.Parse("30,0,0").Opacity == 40 && MonitorSettings.Parse("55,1,1").Text == "55,1,1",
            "The monitor settings did not round trip or snap to an offered opacity.");
        foreach (string damaged in new[] { "", "85", "85,1", "85,1,0,0", "x,1,0", "29,0,0", "101,0,0", "-5,0,0", "85,2,0", "85,1,yes", "85, 1,0" })
            Require(MonitorSettings.Parse(damaged) == MonitorSettings.Default, "A damaged monitor setting was applied: " + damaged);
        Require(new MonitorSettings(100, false, false).Alpha == 255 && new MonitorSettings(40, false, false).Alpha == 102 && new MonitorSettings(85, false, false).Alpha == 216,
            "The opacity did not become the alpha of the window.");
        Require(MonitorSettings.Opacities.All(choice => MonitorSettings.Snap(choice) == choice), "An offered opacity does not snap to itself.");
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial long GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial long SetWindowLongPtr(nint window, int index, long value);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id, nuint data);
    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
