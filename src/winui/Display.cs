using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;
using Windows.Graphics;

namespace NksTaskMgr.WinUI;

public static partial class Display
{
    public static string Number(double value, string unit, int digits = 1) => value.ToString("N" + digits, Loc.Culture) + unit;
    public static string Timestamp(DateTime value) => value.ToString(Loc.Language == "cs" ? "d. M. yyyy HH:mm:ss" : "G", Loc.Culture);
    public static string Metric(Metric value, string unit, double divisor = 1) => value.State == SampleState.Valid
        ? Number(value.Value / divisor, unit) : value.State switch {
            SampleState.First => Loc.T("První vzorek"), SampleState.Stale => Loc.T("Zastaralá data"),
            SampleState.AccessDenied => Loc.T("Chybí oprávnění"), SampleState.Gap => Loc.T("Mezera"), _ => Loc.T("Měření nedostupné")
        };
    public static string Bytes(ulong value) => value switch {
        _ when value >= Tera => Number(value / Tera, TeraUnit, 2),
        _ when value >= Giga => Number(value / Giga, GigaUnit, 2),
        _ when value >= Mega => Number(value / Mega, MegaUnit, 1),
        _ when value >= Kilo => Number(value / Kilo, KiloUnit, 1),
        _ => value.ToString("N0", Loc.Culture) + " B"
    };
    /// <summary>Shows a native "3200 MHz" fact as "3,20 GHz"; any other text is returned unchanged.</summary>
    public static string Frequency(string value) => value.EndsWith(" MHz", StringComparison.Ordinal)
        && int.TryParse(value.AsSpan(0, value.Length - 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int mhz)
        ? Number(mhz / 1000d, " GHz", 2) : value;
    public static SolidColorBrush Brush(uint color) => ThemePalette.Brush(color);
    public static uint ResourceColor(ResourceKind kind) => kind switch {
        ResourceKind.Cpu => 0x80c5c0, ResourceKind.Memory => 0xabb0f1, ResourceKind.Disk => 0x83bca0,
        ResourceKind.Gpu => 0xcc9bb6, ResourceKind.Battery => 0xc3c77b, _ => 0xdfaf76
    };

    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint window);

    /// <summary>Resizes a window to a size given in DIPs at the DPI of its monitor, kept inside the monitor work area.</summary>
    internal static double DpiScale(this AppWindow window)
    {
        uint dpi = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(window.Id));
        return (dpi == 0 ? 96 : dpi) / 96d;
    }

    public static void ResizeDip(this AppWindow window, int width, int height)
    {
        double scale = window.DpiScale();
        var area = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest).WorkArea;
        int w = Math.Min((int)Math.Round(width * scale), area.Width), h = Math.Min((int)Math.Round(height * scale), area.Height);
        // The default cascade position can push a clamped window past the right or bottom edge.
        var at = window.Position;
        window.MoveAndResize(new RectInt32(Math.Clamp(at.X, area.X, area.X + area.Width - w), Math.Clamp(at.Y, area.Y, area.Y + area.Height - h), w, h));
    }

    /// <summary>True when the window lies inside its monitor work area, allowing the invisible resize border.</summary>
    internal static bool InsideWorkArea(this AppWindow window)
    {
        var area = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest).WorkArea;
        const int border = 12;
        return window.Position.X >= area.X - border && window.Position.Y >= area.Y - border
            && window.Position.X + window.Size.Width <= area.X + area.Width + border && window.Position.Y + window.Size.Height <= area.Y + area.Height + border;
    }
}
