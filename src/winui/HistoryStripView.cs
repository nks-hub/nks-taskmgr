using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The strip of the Prostředky page: a low curve of the whole period, with the visible window as a frame that is moved by its
/// body and resized by both edges, with the mouse and the keyboard. It reports what was asked and holds no state of the window;
/// UI Automation sees it as a range whose value is where the window starts.
/// </summary>
internal sealed partial class HistoryStripView : Grid
{
    private const double Edge = 6, PlotHeight = 28;
    private readonly Canvas plot = new() { Height = PlotHeight, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Border track = new() { Background = Display.Brush(0x12181c), BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), IsHitTestVisible = false };
    private readonly ShapePath area = new() { IsHitTestVisible = false }, line = new() { StrokeThickness = 1, IsHitTestVisible = false };
    private readonly Rectangle frame = new() { Stroke = Display.Brush(0xe9eef0), StrokeThickness = 1.5, RadiusX = 3, RadiusY = 3, IsHitTestVisible = false };
    private readonly Rectangle shade = new() { Fill = Display.Brush(0xabb0f1), Opacity = .2, RadiusX = 3, RadiusY = 3, IsHitTestVisible = false };
    private readonly Rectangle left = new() { Width = Edge, Fill = Display.Brush(0xe9eef0), RadiusX = 2, RadiusY = 2, IsHitTestVisible = false }, right = new() { Width = Edge, Fill = Display.Brush(0xe9eef0), RadiusX = 2, RadiusY = 2, IsHitTestVisible = false };
    private readonly TextBlock first = Caption(), last = Caption();
    private long periodStart, periodEnd, windowStart, windowEnd, nowMs;
    private HistoryPicture? picture;
    private uint color = 0x80c5c0;
    private uint? paintedColor;
    private double maximum = 100;
    private (HistoryPicture? Picture, long Start, long End, double Maximum, uint Color, double Width) drawn;
    private enum Grab { None, Body, Start, End }
    private Grab grab;
    private double grabbedX;
    private bool edgeCursor;
    private long grabbedStart;

    /// <summary>The window moved by this many milliseconds.</summary>
    internal event Action<long>? Moved;
    /// <summary>The left edge was moved to this moment.</summary>
    internal event Action<long>? StartChanged;
    /// <summary>The right edge was moved to this moment.</summary>
    internal event Action<long>? EndChanged;
    /// <summary>The strip was clicked outside the frame: the window is to be centred on this moment.</summary>
    internal event Action<long>? Centered;

    private static TextBlock Caption() => new() { FontFamily = UiTypography.Font, FontSize = 11, Foreground = Display.Brush(0x95a4ad), IsHitTestVisible = false };

    internal HistoryStripView()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        IsTabStop = true;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition()); ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        plot.Children.Add(area); plot.Children.Add(line); plot.Children.Add(shade); plot.Children.Add(frame); plot.Children.Add(left); plot.Children.Add(right);
        Children.Add(track); Children.Add(plot); Grid.SetColumnSpan(track, 2); Grid.SetColumnSpan(plot, 2); track.Height = PlotHeight;
        first.HorizontalAlignment = HorizontalAlignment.Left; last.HorizontalAlignment = HorizontalAlignment.Right;
        Children.Add(first); Children.Add(last); Grid.SetRow(first, 1); Grid.SetRow(last, 1); Grid.SetColumn(last, 1);
        AutomationProperties.SetAutomationId(this, "history-strip");
        AutomationProperties.SetName(this, Loc.T("Zobrazené okno v období. Šipky okno posouvají, Shift s šipkou mění začátek, Ctrl s šipkou konec."));
        ToolTipService.SetToolTip(this, Loc.T("Rámeček je zobrazené okno: tažením se posouvá, za okraje se mění. Šipky ho posouvají, Shift s šipkou mění začátek, Ctrl s šipkou konec."));
        PointerMoved += (_, args) => OnPointerMoved(args);
        PointerPressed += (_, args) => OnPointerPressed(args);
        PointerReleased += (_, args) => { if (grab != Grab.None) { grab = Grab.None; ReleasePointerCapture(args.Pointer); } };
        PointerCaptureLost += (_, _) => grab = Grab.None;
        KeyDown += (_, args) => OnKey(args);
        GotFocus += (_, _) => track.BorderBrush = Display.Brush(0xe9eef0);
        LostFocus += (_, _) => track.BorderBrush = Display.Brush(0x2c363d);
        plot.SizeChanged += (_, _) => { plot.Clip = new RectangleGeometry { Rect = new Rect(0, 0, plot.ActualWidth, PlotHeight) }; drawn = default; Render(); };
        Loaded += (_, _) => { Appearance.Changed += AppearanceChanged; AppearanceChanged(); };
        Unloaded += (_, _) => Appearance.Changed -= AppearanceChanged;
    }

    internal double PlotWidth => plot.ActualWidth;
    internal long PeriodMs => periodEnd - periodStart;
    internal long WindowMs => windowEnd - windowStart;
    internal long WindowStartMs => windowStart;

    /// <summary>How long a pixel of the strip is, for the distance at which the end of the window counts as now.</summary>
    internal long MsPerPixel => plot.ActualWidth > 0 ? (long)Math.Ceiling(PeriodMs / plot.ActualWidth) : 0;

    private void AppearanceChanged()
    {
        paintedColor = null; track.BorderBrush = Display.Brush(0x2c363d); drawn = default; Render();
    }

    /// <summary>Sets the curve of the period, the period itself and the window inside it.</summary>
    internal void Show(HistoryPicture? curve, double scale, uint stroke, long periodStartMs, long periodEndMs, long windowStartMs, long windowEndMs, long now)
    {
        picture = curve; maximum = scale > 0 ? scale : 1; color = stroke; nowMs = now;
        periodStart = periodStartMs; periodEnd = Math.Max(periodStartMs + 1, periodEndMs); windowStart = windowStartMs; windowEnd = windowEndMs;
        Render();
    }

    private static string Label(long ms) => HistoryRange.Day(DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime) + " " + DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("t", Loc.Culture);

    private void Render()
    {
        double width = plot.ActualWidth;
        first.Text = Label(periodStart); last.Text = Label(periodEnd);
        string window = Loc.F("Okno: {0} – {1}", Label(windowStart), Label(windowEnd));
        AutomationProperties.SetHelpText(this, window);
        if (width <= 0) return;
        var (leftEdge, size) = HistoryAxis.Frame(periodStart, periodEnd, windowStart, windowEnd, width);
        Canvas.SetLeft(frame, leftEdge); Canvas.SetTop(frame, 0); frame.Width = size; frame.Height = PlotHeight;
        Canvas.SetLeft(shade, leftEdge); Canvas.SetTop(shade, 0); shade.Width = size; shade.Height = PlotHeight;
        Canvas.SetLeft(left, leftEdge); Canvas.SetTop(left, 6); left.Height = PlotHeight - 12;
        Canvas.SetLeft(right, leftEdge + size - Edge); Canvas.SetTop(right, 6); right.Height = PlotHeight - 12;
        var state = (picture, periodStart, periodEnd, maximum, color, width);
        if (drawn == state) return;
        drawn = state;
        if (picture is null) { area.Data = line.Data = null; return; }
        if (paintedColor != color) {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            var rgb = ThemePalette.Color(color, 90);
            brush.GradientStops.Add(new GradientStop { Color = rgb, Offset = 0 });
            rgb.A = 20; brush.GradientStops.Add(new GradientStop { Color = rgb, Offset = 1 });
            area.Fill = brush; line.Stroke = Display.Brush(color); paintedColor = color;
        }
        area.Data = GraphShape.ToGeometry(HistoryShape.Build(picture.Points, periodStart, periodEnd, width, PlotHeight - 2, maximum, true));
        line.Data = GraphShape.ToGeometry(HistoryShape.Build(picture.Points, periodStart, periodEnd, width, PlotHeight - 2, maximum, false));
    }

    private long TimeAt(double x) => HistoryAxis.TimeAt(x, plot.ActualWidth, periodStart, periodEnd);

    private void OnPointerPressed(PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(plot);
        if (!point.Properties.IsLeftButtonPressed || plot.ActualWidth <= 0 || PeriodMs <= 0) return;
        Focus(FocusState.Pointer);
        var (frameLeft, size) = HistoryAxis.Frame(periodStart, periodEnd, windowStart, windowEnd, plot.ActualWidth);
        double x = point.Position.X;
        grab = Math.Abs(x - frameLeft) <= Edge ? Grab.Start : Math.Abs(x - (frameLeft + size)) <= Edge ? Grab.End : x > frameLeft && x < frameLeft + size ? Grab.Body : Grab.None;
        if (grab == Grab.None) {
            // A click beside the frame brings the window there, and the same press goes on to drag it.
            Centered?.Invoke(TimeAt(x)); grab = Grab.Body; grabbedStart = windowStart;
            (frameLeft, size) = HistoryAxis.Frame(periodStart, periodEnd, windowStart, windowEnd, plot.ActualWidth);
            grabbedX = frameLeft + size / 2;
        } else { grabbedX = x; grabbedStart = windowStart; }
        CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void OnPointerMoved(PointerRoutedEventArgs args)
    {
        if (plot.ActualWidth <= 0) return;
        double x = args.GetCurrentPoint(plot).Position.X;
        if (grab == Grab.None) {
            var (frameLeft, size) = HistoryAxis.Frame(periodStart, periodEnd, windowStart, windowEnd, plot.ActualWidth);
            bool edge = Math.Abs(x - frameLeft) <= Edge || Math.Abs(x - (frameLeft + size)) <= Edge;
            if (edge != edgeCursor) {
                edgeCursor = edge;
                ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(edge ? Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast : Microsoft.UI.Input.InputSystemCursorShape.Arrow);
            }
            return;
        }
        long time = TimeAt(x);
        switch (grab) {
            case Grab.Start: StartChanged?.Invoke(time); break;
            case Grab.End: EndChanged?.Invoke(time); break;
            default:
                // The distance from where the frame was grabbed, so that a window held at the limit does not drift from the pointer.
                long wanted = grabbedStart + (long)Math.Round((x - grabbedX) * PeriodMs / plot.ActualWidth);
                Moved?.Invoke(wanted - windowStart);
                break;
        }
    }

    private void OnKey(KeyRoutedEventArgs args)
    {
        bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        bool control = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        long step = Math.Max(1000, WindowMs / 10);
        switch (args.Key) {
            case VirtualKey.Left or VirtualKey.Right:
                int sign = args.Key == VirtualKey.Left ? -1 : 1;
                if (shift) StartChanged?.Invoke(windowStart + sign * step);
                else if (control) EndChanged?.Invoke(windowEnd + sign * step);
                else Moved?.Invoke(sign * step);
                break;
            case VirtualKey.PageUp: Moved?.Invoke(-WindowMs); break;
            case VirtualKey.PageDown: Moved?.Invoke(WindowMs); break;
            case VirtualKey.Home: Moved?.Invoke(-PeriodMs); break;
            case VirtualKey.End: Moved?.Invoke(PeriodMs); break;
            default: return;
        }
        args.Handled = true;
    }

    /// <summary>Moves the window as a range provider asks: the value is the distance of its start from the start of the period.</summary>
    private void SetOffset(double value) => Moved?.Invoke((long)Math.Round(value) - (windowStart - periodStart));

    protected override AutomationPeer OnCreateAutomationPeer() => new StripPeer(this);

    private sealed partial class StripPeer(HistoryStripView owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override string GetClassNameCore() => nameof(HistoryStripView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override bool IsKeyboardFocusableCore() => true;
        protected override object? GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
        public double Value => owner.windowStart - owner.periodStart;
        public bool IsReadOnly => false;
        public double Maximum => Math.Max(0, owner.PeriodMs - owner.WindowMs);
        public double Minimum => 0;
        public double LargeChange => owner.WindowMs;
        public double SmallChange => Math.Max(1000, owner.WindowMs / 10);
        public void SetValue(double value) { if (double.IsFinite(value)) owner.SetOffset(Math.Clamp(value, Minimum, Maximum)); }
    }
}
