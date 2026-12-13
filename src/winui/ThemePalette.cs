using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace NksTaskMgr.WinUI;

internal static class ThemePalette
{
    private static readonly Dictionary<uint, SolidColorBrush> brushes = [];

    internal static SolidColorBrush Brush(uint color)
    {
        if (!brushes.TryGetValue(color, out var brush)) {
            brush = new SolidColorBrush(Color(color));
            brushes.Add(color, brush);
        }
        return brush;
    }

    /// <summary>Label on a selected (0x28343b) fill: secondary text normally, HighlightText in high contrast.</summary>
    internal const uint SelectedLabel = 0x0195a4ad;

    /// <summary>Heat-map tint of a process cell for steps 1 to 4; step 0 has none. The brushes are shared by all cells.</summary>
    internal static SolidColorBrush? Heat(int step) => step <= 0 ? null : Brush(HeatBase + (uint)Math.Min(step, 4));
    private const uint HeatBase = 0x02000000;

    /// <summary>Colour a palette key stands for in the dark or the light palette, as 0xRRGGBB.</summary>
    internal static uint Resolve(uint color, bool dark) => dark ? color switch {
        0x12181c => 0x14171a, 0x171d21 => 0x181b1e, 0x1d252a => 0x202428,
        0x222d34 => 0x242a2f, 0x232d34 => 0x252c32, 0x253039 => 0x29323a,
        0x263138 => 0x293137, 0x28343b => 0x2c363e, 0x2c363d => 0x30363b,
        _ => color
    } : color switch {
        0x12181c => 0xedf1f4, 0x171d21 => 0xf5f7f9, 0x1d252a => 0xffffff,
        0x22282d => 0xe8edf1, 0x222d34 => 0xe9eff3, 0x232d34 => 0xe9eff3, 0x253039 => 0xdce6ec,
        0x263138 => 0xe6ebef, 0x28343b => 0xdce7ee, 0x2c363d => 0xd5dde3,
        0x31494b => 0xd7eeeb, 0x33414a => 0xcddce6, 0x3b3024 => 0xfae8ce,
        0x3b4851 => 0xc5cfd6, 0x52616a => 0x8d9da8, 0x95a4ad => 0x566874,
        0xd7dfe3 => 0x26333c, 0xe9eef0 => 0x1b2832, 0xedc08b => 0x8a5214,
        0xef835f => 0xaa3818, 0x80c5c0 => 0x177e79, 0x83bca0 => 0x2a815d,
        0xabb0f1 => 0x6158b3, 0xcc9bb6 => 0x9d4278, 0xdfaf76 => 0x916224,
        _ => color
    };

    internal static Windows.UI.Color Color(uint color, byte alpha = 255)
    {
        if (color >> 24 == HeatBase >> 24) {
            // An amber wash over the row, so selection and hover fills stay visible; high contrast keeps the system colours alone.
            if (Appearance.IsHighContrast) return Windows.UI.Color.FromArgb(0, 0, 0, 0);
            uint step = color & 0xff;
            return Appearance.IsDark
                ? Windows.UI.Color.FromArgb(step switch { 1 => 0x1a, 2 => 0x33, 3 => 0x52, _ => 0x73 }, 0xd9, 0xa0, 0x3f)
                : Windows.UI.Color.FromArgb(step switch { 1 => 0x26, 2 => 0x4d, 3 => 0x80, _ => 0xbf }, 0xf2, 0xa9, 0x3b);
        }
        if (color == SelectedLabel) {
            if (!Appearance.IsHighContrast) return Color(0x95a4ad, alpha);
            var text = Appearance.SystemColor(Windows.UI.ViewManagement.UIElementType.HighlightText);
            return Windows.UI.Color.FromArgb(alpha, text.R, text.G, text.B);
        }
        if (Appearance.IsHighContrast) {
            var system = Appearance.SystemColor(HighContrastRole(color));
            return Windows.UI.Color.FromArgb(alpha, system.R, system.G, system.B);
        }
        uint value = Resolve(color, Appearance.IsDark);
        return Windows.UI.Color.FromArgb(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    /// <summary>Maps a dark-palette color to the Windows high contrast role: surfaces to Window, the selected
    /// navigation fill to Highlight, data series to Hotlight and every text or line to WindowText.</summary>
    internal static Windows.UI.ViewManagement.UIElementType HighContrastRole(uint color) => color switch {
        0x28343b => Windows.UI.ViewManagement.UIElementType.Highlight,
        0x2c363d or 0x22282d or 0x3b4851 or 0x52616a => Windows.UI.ViewManagement.UIElementType.WindowText,
        0xedc08b or 0xef835f or 0x80c5c0 or 0x83bca0 or 0xabb0f1 or 0xcc9bb6 or 0xdfaf76 => Windows.UI.ViewManagement.UIElementType.Hotlight,
        _ => 0.2126 * (color >> 16 & 0xff) + 0.7152 * (color >> 8 & 0xff) + 0.0722 * (color & 0xff) < 100
            ? Windows.UI.ViewManagement.UIElementType.Window : Windows.UI.ViewManagement.UIElementType.WindowText
    };

    internal static void Refresh()
    {
        foreach (var (color, brush) in brushes) brush.Color = Color(color);
    }

    internal static void AddResources(ResourceDictionary resources)
    {
        resources["NksDividerBrush"] = Brush(0x2c363d);
        resources["NksRowDividerBrush"] = Brush(0x22282d);
        resources["NksSecondaryTextBrush"] = Brush(0x95a4ad);
        resources["NksServiceBadgeBrush"] = Brush(0x222d34);
        resources["NksTransmitBrush"] = Brush(0x80c5c0);
        resources["NksGripBrush"] = Brush(0x3b4851);
    }

    /// <summary>
    /// Buttons draw their rest fill from the palette, so the pointer-over and pressed fills must come from it too: the Windows
    /// defaults are nearly invisible on the light palette, take the fill of a selected tab and grey the text out like a disabled button.
    /// High contrast keeps the system values, which is why only the Light and Dark theme dictionaries are set; dialogs keep theirs too.
    /// </summary>
    internal static void AddButtonStates(ResourceDictionary resources)
    {
        foreach (string theme in new[] { "Light", "Dark" }) {
            var states = new ResourceDictionary();
            foreach (string control in new[] { "Button", "ToggleButton" }) {
                states[control + "BackgroundPointerOver"] = Brush(0x263138);
                states[control + "BackgroundPressed"] = Brush(0x222d34);
                states[control + "ForegroundPointerOver"] = states[control + "ForegroundPressed"] = Brush(0xe9eef0);
            }
            resources.ThemeDictionaries[theme] = states;
        }
    }
}
