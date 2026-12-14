using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;
using Windows.Graphics;
using Windows.System;

namespace NksTaskMgr.WinUI;

/// <summary>A monitor of the desktop: its whole area and the part the taskbar and other docked bars leave free.</summary>
internal readonly record struct ScreenArea(RectInt32 Monitor, RectInt32 Work);

/// <summary>Where the quick overview opens: beside the icon that was used, on the side the taskbar is, inside the free area of one monitor.</summary>
internal static class QuickPanelPlacement
{
    internal const int Gap = 8;

    /// <summary>
    /// Places a panel of <paramref name="size"/> pixels at the notification icon whose rectangle is <paramref name="anchor"/>. The monitor is the
    /// one that holds the middle of the icon, or the nearest one. The taskbar edge is the side where the free area is smaller than the monitor,
    /// the nearest of them to the icon when several are; with an auto-hidden taskbar nothing differs and the nearest edge of the monitor counts.
    /// The result lies inside the free area whenever the panel fits in it.
    /// </summary>
    internal static RectInt32 Place(RectInt32 anchor, SizeInt32 size, IReadOnlyList<ScreenArea> areas, int gap = Gap)
    {
        if (areas.Count == 0) return new(anchor.X, anchor.Y, size.Width, size.Height);
        int cx = anchor.X + anchor.Width / 2, cy = anchor.Y + anchor.Height / 2;
        var area = Pick(areas, cx, cy);
        var monitor = area.Monitor; var work = area.Work;
        int w = size.Width, h = size.Height;
        int x, y;
        switch (Edge(monitor, work, cx, cy)) {
            case 1: x = cx - w / 2; y = Math.Max(anchor.Y + anchor.Height + gap, work.Y + gap); break;
            case 2: x = Math.Max(anchor.X + anchor.Width + gap, work.X + gap); y = cy - h / 2; break;
            case 3: x = Math.Min(anchor.X - w - gap, work.X + work.Width - w - gap); y = cy - h / 2; break;
            default: x = cx - w / 2; y = Math.Min(anchor.Y - h - gap, work.Y + work.Height - h - gap); break;
        }
        x = Math.Max(work.X, Math.Min(x, work.X + work.Width - w));
        y = Math.Max(work.Y, Math.Min(y, work.Y + work.Height - h));
        return new(x, y, w, h);
    }

    private static ScreenArea Pick(IReadOnlyList<ScreenArea> areas, int x, int y)
    {
        var best = areas[0]; long bestDistance = long.MaxValue;
        foreach (var area in areas) {
            var m = area.Monitor;
            long dx = Math.Max(0, Math.Max(m.X - x, x - (m.X + m.Width - 1))), dy = Math.Max(0, Math.Max(m.Y - y, y - (m.Y + m.Height - 1)));
            long distance = dx * dx + dy * dy;
            if (distance < bestDistance) { best = area; bestDistance = distance; }
        }
        return best;
    }

    /// <summary>The taskbar side as 0 bottom, 1 top, 2 left, 3 right.</summary>
    private static int Edge(RectInt32 monitor, RectInt32 work, int x, int y)
    {
        int bottom = monitor.Y + monitor.Height - y, top = y - monitor.Y, left = x - monitor.X, right = monitor.X + monitor.Width - x;
        bool hasBottom = work.Y + work.Height < monitor.Y + monitor.Height, hasTop = work.Y > monitor.Y,
            hasLeft = work.X > monitor.X, hasRight = work.X + work.Width < monitor.X + monitor.Width;
        bool any = hasBottom || hasTop || hasLeft || hasRight;
        int edge = 0, distance = int.MaxValue;
        void Consider(int candidate, int away, bool present) { if ((present || !any) && away < distance) { edge = candidate; distance = away; } }
        Consider(0, bottom, hasBottom); Consider(1, top, hasTop); Consider(2, left, hasLeft); Consider(3, right, hasRight);
        return edge;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static RectInt32 R(int x, int y, int w, int h) => new(x, y, w, h);
        var size = new SizeInt32(300, 252);
        var main = new ScreenArea(R(0, 0, 1920, 1080), R(0, 0, 1920, 1040));
        // Invented desktops: every taskbar side, an auto-hidden taskbar, a second monitor, one at negative coordinates, an icon in no monitor.
        Require(Place(R(1700, 1048, 16, 24), size, [main]) == R(1558, 780, 300, 252), "A bottom taskbar did not put the panel above the icon.");
        Require(Place(R(1900, 1048, 16, 24), size, [main]) == R(1620, 780, 300, 252), "An icon at the right edge did not keep the panel on the screen.");
        Require(Place(R(1700, 8, 16, 24), size, [new(R(0, 0, 1920, 1080), R(0, 40, 1920, 1040))]) == R(1558, 48, 300, 252), "A top taskbar did not put the panel below the icon.");
        Require(Place(R(20, 500, 24, 24), size, [new(R(0, 0, 1920, 1080), R(60, 0, 1860, 1080))]) == R(68, 386, 300, 252), "A left taskbar did not put the panel beside the icon.");
        Require(Place(R(1880, 500, 24, 24), size, [new(R(0, 0, 1920, 1080), R(0, 0, 1860, 1080))]) == R(1552, 386, 300, 252), "A right taskbar did not put the panel beside the icon.");
        Require(Place(R(1700, 1060, 16, 20), size, [new(R(0, 0, 1920, 1080), R(0, 0, 1920, 1080))]) == R(1558, 800, 300, 252), "An auto-hidden taskbar at the bottom edge was not found by the nearest edge.");
        Require(Place(R(1900, 400, 16, 20), size, [new(R(0, 0, 1920, 1080), R(0, 0, 1920, 1080))]) == R(1592, 284, 300, 252), "An auto-hidden taskbar at the right edge was not found by the nearest edge.");
        var second = new ScreenArea(R(1920, 0, 2560, 1440), R(1920, 0, 2560, 1400));
        Require(Place(R(4300, 1408, 16, 24), size, [main, second]) == R(4158, 1140, 300, 252), "The second monitor did not decide where the panel opens.");
        Require(Place(R(1700, 1048, 16, 24), size, [main, second]) == R(1558, 780, 300, 252), "The second monitor moved a panel that belongs to the first.");
        var left = new ScreenArea(R(-1920, 0, 1920, 1080), R(-1920, 0, 1920, 1040));
        Require(Place(R(-100, 1050, 16, 24), size, [left, main]) == R(-300, 780, 300, 252), "A monitor at negative coordinates broke the placement.");
        var far = Place(R(10000, 10000, 16, 16), size, [main, second]);
        Require(far.X >= 1920 && far.X + far.Width <= 4480 && far.Y >= 0 && far.Y + far.Height <= 1400, "An icon outside every monitor did not use the nearest one.");
        Require(Place(R(100, 100, 16, 16), size, [new(R(0, 0, 200, 150), R(0, 0, 200, 150))]) is { X: 0, Y: 0 }, "A panel larger than the free area did not start at its corner.");
        Require(Place(R(5, 6, 16, 16), size, []) == R(5, 6, 300, 252), "A desktop without monitors lost the icon position.");
        foreach (var layout in new[] { main, second, left })
            for (int px = layout.Monitor.X - 40; px < layout.Monitor.X + layout.Monitor.Width + 40; px += 97)
                for (int py = layout.Monitor.Y - 40; py < layout.Monitor.Y + layout.Monitor.Height + 40; py += 89) {
                    var placed = Place(R(px, py, 16, 24), size, [left, main, second]);
                    Require(IsInside(placed, [left, main, second]), "A panel left the free area of every monitor at " + px + "," + py + ".");
                }
    }

    private static bool IsInside(RectInt32 rect, ScreenArea[] areas)
    {
        foreach (var area in areas) {
            var work = area.Work;
            if (rect.X >= work.X && rect.Y >= work.Y && rect.X + rect.Width <= work.X + work.Width && rect.Y + rect.Height <= work.Y + work.Height) return true;
        }
        return false;
    }
}

/// <summary>Takes the raised edge away that Windows leaves around a window without a border and title bar.</summary>
internal static partial class PlainFrame
{
    private const int Style = -16, ExStyle = -20, CornerPreference = 33;
    private const long Frames = 0x00C00000 | 0x00040000, ExFrames = 0x1 | 0x100 | 0x200 | 0x20000;
    private static readonly bool rounded = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>The radius Windows 11 gives the corners of the window, for the line drawn along them; 0 where corners stay square.</summary>
    internal static double Corner => rounded ? 8 : 0;

    internal static unsafe void Apply(nint window)
    {
        SetWindowLongPtr(window, Style, GetWindowLongPtr(window, Style) & ~Frames);
        SetWindowLongPtr(window, ExStyle, GetWindowLongPtr(window, ExStyle) & ~ExFrames);
        SetWindowPos(window, 0, 0, 0, 0, 0, 0x1 | 0x2 | 0x4 | 0x10 | 0x20);
        int round = 2;
        if (rounded) DwmSetWindowAttribute(window, CornerPreference, &round, sizeof(int));
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial long GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static partial long SetWindowLongPtr(nint window, int index, long value);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("dwmapi.dll")] private static unsafe partial int DwmSetWindowAttribute(nint window, int attribute, int* value, int size);
}

/// <summary>
/// The quick overview at the notification icon: a small borderless window over the taskbar with four readings, each with its value and
/// the last minute of its line, and the three busiest processes. It reads the samples the application already has and owns no timer
/// beyond the one-second guard of its own opening; the main window feeds it on its tick while it is open. It closes when it loses the
/// focus and on Escape.
/// </summary>
internal sealed class QuickPanelWindow : Window
{
    internal const int WidthDip = 300, HeightDip = 256, GraphWidth = 96, GraphHeight = 22;
    private static readonly ResourceKind[] Kinds = [ResourceKind.Cpu, ResourceKind.Memory, ResourceKind.Disk, ResourceKind.Gpu];

    private sealed class ReadingLine(ResourceKind kind, string name)
    {
        internal readonly ResourceKind Kind = kind;
        internal readonly TextBlock Name = Text(name, 0x95a4ad), Value = Text("", 0xe9eef0);
        internal readonly Microsoft.UI.Xaml.Shapes.Path Line = new() { StrokeThickness = 1.3, Width = GraphWidth, Height = GraphHeight, VerticalAlignment = VerticalAlignment.Center };
        internal readonly Grid Cell = new() { ColumnSpacing = 6, Height = 34 };
        internal readonly Button Open = new() { Padding = new Thickness(0), MinHeight = 0, Height = 34, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        internal long Revision = -1, Time = -1;
        internal ResourceRow? Row;
    }

    private readonly ContentControl host = new() { IsTabStop = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, UseSystemFocusVisuals = false };
    private readonly ReadingLine[] lines;
    private readonly TextBlock pausedNote = Text("", 0xe0b04a);
    private readonly TextBlock[] processNames = new TextBlock[3], processValues = new TextBlock[3];
    private readonly Grid[] processCells = new Grid[3];
    private readonly Button[] processButtons = new Button[3];
    private readonly ProcessRow?[] processRows = new ProcessRow?[3];
    /// <summary>Asked for when a reading or a process of the panel is clicked; the panel closes first.</summary>
    internal Action<ResourceRow>? OpenDevice { get; set; }
    internal Action<ProcessRow>? OpenProcess { get; set; }
    private bool activated, closed;

    internal QuickPanelWindow()
    {
        Title = Loc.T("Rychlý přehled");
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false); presenter.IsResizable = false; presenter.IsMaximizable = false; presenter.IsMinimizable = false; presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        PlainFrame.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this));
        AppWindow.IsShownInSwitchers = false;
        lines = [new(ResourceKind.Cpu, ThresholdText.Name(ThresholdReading.Cpu)), new(ResourceKind.Memory, ThresholdText.Name(ThresholdReading.Memory)),
            new(ResourceKind.Disk, ThresholdText.Name(ThresholdReading.Disk)), new(ResourceKind.Gpu, "GPU")];
        var stack = new StackPanel { Spacing = 0 };
        pausedNote.Visibility = Visibility.Collapsed; AutomationProperties.SetAutomationId(pausedNote, "quick-panel-paused");
        stack.Children.Add(pausedNote);
        foreach (var line in lines) {
            line.Cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            line.Cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GraphWidth) });
            line.Cell.ColumnDefinitions.Add(new ColumnDefinition());
            line.Name.VerticalAlignment = VerticalAlignment.Center;
            line.Value.VerticalAlignment = VerticalAlignment.Center; line.Value.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(line.Line, 1); Grid.SetColumn(line.Value, 2);
            line.Cell.Children.Add(line.Name); line.Cell.Children.Add(line.Line); line.Cell.Children.Add(line.Value);
            AutomationProperties.SetAutomationId(line.Open, "quick-panel-" + line.Kind.ToString().ToLowerInvariant());
            line.Open.Content = line.Cell;
            var opened = line;
            line.Open.Click += (_, _) => { if (opened.Row is { } row) { Close(); OpenDevice?.Invoke(row); } };
            stack.Children.Add(line.Open);
        }
        stack.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = Display.Brush(0x2c363d) });
        for (int i = 0; i < 3; ++i) {
            var cell = new Grid { Height = 22, ColumnSpacing = 8 };
            cell.ColumnDefinitions.Add(new ColumnDefinition()); cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = Text("", 0xe9eef0); var value = Text("", 0x95a4ad);
            name.VerticalAlignment = value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(value, 1); cell.Children.Add(name); cell.Children.Add(value);
            var button = new Button { Content = cell, Padding = new Thickness(0), MinHeight = 0, Height = 22, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(button, "quick-panel-process-" + (i + 1));
            int place = i;
            button.Click += (_, _) => { if (processRows[place] is { } row) { Close(); OpenProcess?.Invoke(row); } };
            processNames[i] = name; processValues[i] = value; processCells[i] = cell; processButtons[i] = button;
            stack.Children.Add(button);
        }
        host.Content = new Border { Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PlainFrame.Corner), BorderBrush = Display.Brush(0x2c363d), Background = Display.Brush(0x171d21), Child = stack };
        AutomationProperties.SetAutomationId(host, "quick-panel");
        AutomationProperties.SetName(host, Loc.T("Rychlý přehled"));
        host.KeyDown += (_, args) => { if (args.Key == VirtualKey.Escape) { args.Handled = true; Close(); } };
        Appearance.Attach(this, host);
        Content = host;
        Activated += (_, args) => {
            if (args.WindowActivationState == WindowActivationState.Deactivated) { if (activated) Close(); }
            else { activated = true; host.Focus(FocusState.Programmatic); }
        };
        Closed += (_, _) => closed = true;
    }

    private static TextBlock Text(string text, uint color) => new() {
        Text = text, FontSize = 12, FontFamily = UiTypography.Font, Foreground = Display.Brush(color), TextTrimming = TextTrimming.CharacterEllipsis
    };

    /// <summary>
    /// Shows the panel beside the icon. The window is first moved to the icon so that its size is worked out at the DPI of that monitor.
    /// A panel that never got the focus (the shell kept it) would stay open with no way to dismiss it, so it closes after a second.
    /// </summary>
    internal void ShowAt(RectInt32 anchor)
    {
        // The monitor of the icon is asked for directly: the list of DisplayArea.FindAll cannot be enumerated, foreach over it throws.
        var display = DisplayArea.GetFromRect(anchor, DisplayAreaFallback.Nearest);
        AppWindow.Move(new PointInt32(anchor.X, anchor.Y));
        double scale = AppWindow.DpiScale();
        var size = new SizeInt32((int)Math.Round(WidthDip * scale), (int)Math.Round(HeightDip * scale));
        AppWindow.MoveAndResize(QuickPanelPlacement.Place(anchor, size, [new(display.OuterBounds, display.WorkArea)], (int)Math.Round(QuickPanelPlacement.Gap * scale)));
        Activate();
        var guard = DispatcherQueue.CreateTimer(); guard.Interval = TimeSpan.FromSeconds(1); guard.IsRepeating = false;
        guard.Tick += (_, _) => { if (!activated && !closed) Close(); };
        guard.Start();
    }

    /// <summary>Takes the values from the model; text and lines change only where the sample did.</summary>
    internal void Refresh(MonitorModel model, ThresholdTracker tracker)
    {
        if (closed) return;
        // The readings stand still while the collection is paused, which the panel says instead of passing them for live.
        string paused = model.Paused ? Loc.T("Pozastaveno") : "";
        if (pausedNote.Text != paused) { pausedNote.Text = paused; pausedNote.Visibility = paused.Length > 0 ? Visibility.Visible : Visibility.Collapsed; }
        foreach (var line in lines) {
            ResourceRow? best = null; double bestRank = double.NegativeInfinity;
            foreach (var row in model.AllResources) {
                if (row.Kind != line.Kind) continue;
                double rank = !row.Stale && row.Primary.State == SampleState.Valid ? row.Primary.Value : -1;
                if (best is null || rank > bestRank) { best = row; bestRank = rank; }
            }
            line.Row = best;
            var visibility = best is null ? Visibility.Collapsed : Visibility.Visible;
            if (line.Open.Visibility != visibility) line.Open.Visibility = visibility;
            if (best is null) continue;
            // A reading without a value is a dash here: its reason does not fit the width and stands in Výkon.
            string value = best.Primary.State != SampleState.Valid ? "—" : line.Kind == ResourceKind.Gpu ? best.Summary : best.Value;
            if (line.Value.Text != value) line.Value.Text = value;
            var level = line.Kind switch {
                ResourceKind.Cpu => tracker.Level(ThresholdReading.Cpu), ResourceKind.Memory => tracker.Level(ThresholdReading.Memory),
                ResourceKind.Disk => tracker.Level(ThresholdReading.Disk),
                _ => (AlertLevel)Math.Max((int)tracker.Level(ThresholdReading.Gpu), (int)tracker.Level(ThresholdReading.GpuTemperature))
            };
            var ink = Display.Brush(level == AlertLevel.Critical ? 0xf0605Au : level == AlertLevel.High ? 0xf2b93Bu : 0xe9eef0u);
            if (!ReferenceEquals(line.Value.Foreground, ink)) line.Value.Foreground = ink;
            long time = best.History.LastTime;
            if (line.Revision != best.History.Revision || line.Time != time) {
                line.Revision = best.History.Revision; line.Time = time;
                line.Line.Stroke = best.Color;
                line.Line.Data = GraphShape.ToGeometry(best.History.BuildShape(GraphWidth, GraphHeight, time, 60, best.Maximum(time, 60)))!;
            }
            AutomationProperties.SetName(line.Open, line.Name.Text + ": " + value);
        }
        int shown = 0;
        foreach (var process in model.TopConsumers(false)) {
            if (shown >= 3) break;
            if (processNames[shown].Text != process.Name) processNames[shown].Text = process.Name;
            if (processValues[shown].Text != process.CpuText) processValues[shown].Text = process.CpuText;
            AutomationProperties.SetName(processButtons[shown], process.Name + ": " + process.CpuText);
            processRows[shown] = process;
            if (processButtons[shown].Visibility != Visibility.Visible) processButtons[shown].Visibility = Visibility.Visible;
            ++shown;
        }
        for (; shown < 3; ++shown) { processRows[shown] = null; if (processButtons[shown].Visibility != Visibility.Collapsed) processButtons[shown].Visibility = Visibility.Collapsed; }
    }
}
