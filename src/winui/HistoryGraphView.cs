using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Line = Microsoft.UI.Xaml.Shapes.Line;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The graph of the Prostředky page: one quantity over the visible window, drawn from the points of a picture. It marks gaps,
/// the pinned moment or selected stretch and the moment under the pointer, and reports what the user does with the mouse and
/// the keyboard; it holds no state of the window itself, so the page decides what a click or a key means.
/// </summary>
internal sealed partial class HistoryGraphView : Grid
{
    private const double MinimumLabelSpacing = 130;
    private readonly Canvas plot = new() { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Border frame = new() { BorderBrush = Display.Brush(0x52616a), BorderThickness = new Thickness(1), IsHitTestVisible = false };
    private readonly ShapePath area = new() { IsHitTestVisible = false }, line = new() { StrokeThickness = 1.6, IsHitTestVisible = false };
    private readonly List<Line> horizontal = [], vertical = [];
    private readonly List<Rectangle> gapBands = [];
    private readonly List<TextBlock> tickLabels = [];
    private readonly Rectangle selection = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false, Opacity = .28 };
    private readonly Line moment = new() { StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false }, cursor = new() { StrokeThickness = 1, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Border bubble = new() { Visibility = Visibility.Collapsed, Background = Display.Brush(0x12181c), BorderBrush = Display.Brush(0x52616a), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(2) };
    private readonly Button zoomSelection = new() { Content = Loc.T("Přiblížit na výběr"), FontSize = 12, Height = 26, MinHeight = 0, Padding = new Thickness(8, 0, 8, 0), FontFamily = UiTypography.Font };
    private readonly Button clearSelection = new() { Content = "✕", FontSize = 11, Height = 26, Width = 26, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0), FontFamily = UiTypography.Font };
    private readonly TextBlock upper = Caption(), middle = Caption(), lower = Caption(), notice = new() { FontFamily = UiTypography.Font, FontSize = 12, Foreground = Display.Brush(0x95a4ad), IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas axis = new() { Height = 18, Margin = new Thickness(0, 2, 0, 0) };
    private readonly List<long> ticks = [];
    private HistoryPicture? picture;
    private ChartUnit unit;
    private double maximum = 100;
    private uint color = 0x80c5c0;
    private uint? paintedColor;
    private HistoryPick? pick;
    private long? hover;
    private long nowMs;
    private (double X, long Time)? press;
    private bool dragging;
    private long dragged;
    private (HistoryPicture? Picture, long Start, long End, double Maximum, uint Color, double Width, double Height, long NowMinute) drawn;

    /// <summary>The moment under the pointer or at the keyboard cursor; null when the pointer left.</summary>
    internal event Action<long?>? Hovered;
    /// <summary>A click: the moment to pin.</summary>
    internal event Action<long>? Pinned;
    /// <summary>A drag from one moment to another; the last report of a drag is final.</summary>
    internal event Action<long, long, bool>? Dragged;
    /// <summary>The wheel with Ctrl: the moment under the pointer and the factor of the window.</summary>
    internal event Action<long, double>? ZoomRequested;
    /// <summary>An arrow key: the direction, and whether Shift extends the stretch.</summary>
    internal event Action<int, bool>? Stepped;
    internal event Action? ZoomSelectionRequested, ClearSelectionRequested, EscapePressed;

    private static TextBlock Caption() => new() { FontFamily = UiTypography.Font, FontSize = 11, Foreground = Display.Brush(0x95a4ad), IsHitTestVisible = false };

    internal HistoryGraphView()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        IsTabStop = true; MinHeight = 56;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition()); RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < 3; ++i) { var rule = new Line { Stroke = Display.Brush(0x2c363d), StrokeThickness = 1, IsHitTestVisible = false }; horizontal.Add(rule); plot.Children.Add(rule); }
        plot.Children.Add(area); plot.Children.Add(line); plot.Children.Add(selection); plot.Children.Add(moment); plot.Children.Add(cursor); plot.Children.Add(notice);
        var scale = new Grid { MinWidth = 72, Margin = new Thickness(0, 0, 6, 0) };
        foreach (var label in new[] { upper, middle, lower }) { label.HorizontalAlignment = HorizontalAlignment.Right; scale.Children.Add(label); }
        upper.VerticalAlignment = VerticalAlignment.Top; middle.VerticalAlignment = VerticalAlignment.Center; lower.VerticalAlignment = VerticalAlignment.Bottom;
        Children.Add(scale); Children.Add(plot); Children.Add(frame); Children.Add(axis);
        Grid.SetColumn(plot, 1); Grid.SetColumn(frame, 1); Grid.SetColumn(axis, 1); Grid.SetRow(axis, 1);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        buttons.Children.Add(zoomSelection); buttons.Children.Add(clearSelection);
        bubble.Child = buttons; plot.Children.Add(bubble);
        ToolTipService.SetToolTip(zoomSelection, Loc.T("Zobrazí jen vybraný úsek (Enter)"));
        ToolTipService.SetToolTip(clearSelection, Loc.T("Zruší výběr (Esc)"));
        AutomationProperties.SetAutomationId(zoomSelection, "history-zoom-selection"); AutomationProperties.SetAutomationId(clearSelection, "history-clear-selection");
        AutomationProperties.SetName(zoomSelection, Loc.T("Přiblížit na výběr")); AutomationProperties.SetName(clearSelection, Loc.T("Zrušit výběr"));
        zoomSelection.Click += (_, _) => ZoomSelectionRequested?.Invoke();
        clearSelection.Click += (_, _) => ClearSelectionRequested?.Invoke();
        AutomationProperties.SetAutomationId(this, "history-graph");
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
        PointerMoved += (_, args) => OnPointerMoved(args);
        PointerPressed += (_, args) => OnPointerPressed(args);
        PointerReleased += (_, args) => OnPointerReleased(args);
        // A drag that loses the pointer (another window took it) ends where it was, so the page does not wait for its end.
        PointerCaptureLost += (_, _) => { if (press is { } start && dragging) { press = null; dragging = false; Dragged?.Invoke(start.Time, dragged, true); } press = null; dragging = false; };
        PointerExited += (_, _) => { if (press is null) { hover = null; Hovered?.Invoke(null); Paint(); } };
        PointerWheelChanged += (_, args) => OnWheel(args);
        KeyDown += (_, args) => OnKey(args);
        GotFocus += (_, _) => frame.BorderBrush = Display.Brush(0xe9eef0);
        LostFocus += (_, _) => frame.BorderBrush = Display.Brush(0x52616a);
        plot.SizeChanged += (_, _) => {
            for (int i = 0; i < horizontal.Count; ++i) { var rule = horizontal[i]; rule.X2 = plot.ActualWidth; rule.Y1 = rule.Y2 = plot.ActualHeight * i / 2; }
            plot.Clip = new RectangleGeometry { Rect = new Rect(0, 0, plot.ActualWidth, plot.ActualHeight) };
            Notice(notice.Text); Render();
        };
        Loaded += (_, _) => { Appearance.Changed += AppearanceChanged; AppearanceChanged(); };
        Unloaded += (_, _) => Appearance.Changed -= AppearanceChanged;
    }

    /// <summary>Width of the plot in pixels; 0 before the first layout.</summary>
    internal double PlotWidth => plot.ActualWidth;

    protected override AutomationPeer OnCreateAutomationPeer() => new GraphPeer(this);

    private sealed partial class GraphPeer(HistoryGraphView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(HistoryGraphView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsKeyboardFocusableCore() => true;
    }

    private void AppearanceChanged()
    {
        paintedColor = null; moment.Stroke = Display.Brush(0xe9eef0); cursor.Stroke = Display.Brush(0x95a4ad); selection.Fill = Display.Brush(0xabb0f1);
        foreach (var rule in horizontal) rule.Stroke = Display.Brush(0x2c363d);
        drawn = default; Render();
    }

    /// <summary>Sets what is drawn. The picture brings its own window, so a picture of an older window stays drawn as it was until a newer one comes.</summary>
    internal void Show(HistoryPicture? next, ChartUnit valueUnit, double scale, uint stroke, HistoryPick? marked, long now)
    {
        picture = next; unit = valueUnit; maximum = scale > 0 ? scale : 1; color = stroke; pick = marked; nowMs = now;
        Render();
    }

    /// <summary>The text over an empty plot: that the history is being read, or why it cannot be shown.</summary>
    internal void Notice(string text)
    {
        notice.Text = text; notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        notice.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(notice, Math.Max(0, (plot.ActualWidth - notice.DesiredSize.Width) / 2)); Canvas.SetTop(notice, Math.Max(0, (plot.ActualHeight - notice.DesiredSize.Height) / 2));
    }

    /// <summary>The moment the pointer or the keyboard cursor stands at, drawn as a thin line.</summary>
    internal void SetCursor(long? time) { hover = time; Paint(); }


    private long TimeAt(double x) => picture is null ? 0 : HistoryAxis.TimeAt(x, PlotWidth, picture.StartMs, picture.EndMs);

    private void Render()
    {
        double width = plot.ActualWidth, height = plot.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var state = (picture, picture?.StartMs ?? 0, picture?.EndMs ?? 0, maximum, color, width, height, nowMs / 60_000);
        bool same = drawn == state;
        drawn = state;
        if (!same) {
            if (picture is null) { area.Data = line.Data = null; }
            else {
                if (paintedColor != color) {
                    var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                    var rgb = ThemePalette.Color(color, 65);
                    brush.GradientStops.Add(new GradientStop { Color = rgb, Offset = 0 });
                    rgb.A = 8; brush.GradientStops.Add(new GradientStop { Color = rgb, Offset = 1 });
                    area.Fill = brush; line.Stroke = Display.Brush(color); paintedColor = color;
                }
                area.Data = GraphShape.ToGeometry(HistoryShape.Build(picture.Points, picture.StartMs, picture.EndMs, width, height, maximum, true));
                line.Data = GraphShape.ToGeometry(HistoryShape.Build(picture.Points, picture.StartMs, picture.EndMs, width, height, maximum, false));
            }
            UpdateAxes(width);
        }
        Paint();
    }

    private void UpdateAxes(double width)
    {
        string Value(double value) => HistoryReadout.Format(value, unit, maximum);
        upper.Text = picture is null ? "" : Value(maximum); middle.Text = picture is null ? "" : Value(maximum / 2); lower.Text = picture is null ? "" : Value(0);
        // The marks of the time axis: round times of the local clock, with a thin line over each.
        ticks.Clear();
        if (picture is not null) HistoryTicks.Build(picture.StartMs, picture.EndMs, (int)Math.Max(1, width / MinimumLabelSpacing), utc => (long)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(utc, -62_135_596_800_000, 253_402_300_799_000))).TotalMilliseconds, ticks);
        long step = picture is null ? 0 : HistoryTicks.StepFor(picture.EndMs - picture.StartMs, (int)Math.Max(1, width / MinimumLabelSpacing));
        while (tickLabels.Count < ticks.Count) { var label = Caption(); tickLabels.Add(label); axis.Children.Add(label); }
        while (vertical.Count < ticks.Count) { var rule = new Line { Stroke = Display.Brush(0x263138), StrokeThickness = 1, IsHitTestVisible = false }; vertical.Add(rule); plot.Children.Insert(0, rule); }
        for (int i = 0; i < tickLabels.Count; ++i) {
            bool used = i < ticks.Count;
            tickLabels[i].Visibility = vertical[i].Visibility = used ? Visibility.Visible : Visibility.Collapsed;
            if (!used) continue;
            double x = HistoryAxis.XAt(ticks[i], width, picture!.StartMs, picture.EndMs);
            tickLabels[i].Text = step >= 86_400_000 ? HistoryRange.Day(DateTimeOffset.FromUnixTimeMilliseconds(ticks[i]).LocalDateTime) : HistoryRange.Moment(ticks[i], nowMs, step < 60_000);
            tickLabels[i].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tickLabels[i], Math.Clamp(x - tickLabels[i].DesiredSize.Width / 2, 0, Math.Max(0, width - tickLabels[i].DesiredSize.Width)));
            vertical[i].X1 = vertical[i].X2 = x; vertical[i].Y1 = 0; vertical[i].Y2 = plot.ActualHeight;
        }
        for (int i = ticks.Count; i < vertical.Count; ++i) vertical[i].Visibility = Visibility.Collapsed;
        // Gaps: stretches of the window with nothing recorded, shaded.
        int band = 0;
        if (picture is not null)
            foreach (var gap in picture.Gaps) {
                if (HistoryGaps.Band(gap, picture.StartMs, picture.EndMs, width) is not { } place) continue;
                if (band == gapBands.Count) { var rectangle = new Rectangle { Fill = Display.Brush(0x52616a), Opacity = .2, IsHitTestVisible = false }; gapBands.Add(rectangle); plot.Children.Insert(0, rectangle); }
                var shown = gapBands[band++];
                shown.Visibility = Visibility.Visible; Canvas.SetLeft(shown, place.Left); Canvas.SetTop(shown, 0); shown.Width = place.Width; shown.Height = plot.ActualHeight;
            }
        for (int i = band; i < gapBands.Count; ++i) gapBands[i].Visibility = Visibility.Collapsed;
    }

    /// <summary>Draws what moves with the pointer and the selection; cheap, and run for every change of either.</summary>
    private void Paint()
    {
        double width = plot.ActualWidth, height = plot.ActualHeight;
        if (width <= 0 || picture is null) { selection.Visibility = moment.Visibility = cursor.Visibility = bubble.Visibility = Visibility.Collapsed; return; }
        long start = picture.StartMs, end = picture.EndMs;
        if (hover is { } at && at >= start && at <= end) {
            cursor.X1 = cursor.X2 = HistoryAxis.XAt(at, width, start, end); cursor.Y1 = 0; cursor.Y2 = height; cursor.Visibility = Visibility.Visible;
        } else cursor.Visibility = Visibility.Collapsed;
        if (pick is not { } chosen || chosen.EndMs < start || chosen.StartMs > end) {
            selection.Visibility = moment.Visibility = bubble.Visibility = Visibility.Collapsed; return;
        }
        double left = HistoryAxis.XAt(chosen.StartMs, width, start, end), right = HistoryAxis.XAt(chosen.EndMs, width, start, end);
        if (chosen.Point) {
            selection.Visibility = Visibility.Collapsed;
            moment.X1 = moment.X2 = left; moment.Y1 = 0; moment.Y2 = height; moment.Visibility = Visibility.Visible;
        } else {
            moment.Visibility = Visibility.Collapsed;
            Canvas.SetLeft(selection, left); Canvas.SetTop(selection, 0); selection.Width = Math.Max(1, right - left); selection.Height = height; selection.Visibility = Visibility.Visible;
        }
        zoomSelection.Visibility = chosen.Point ? Visibility.Collapsed : Visibility.Visible;
        bubble.Visibility = Visibility.Visible;
        bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(bubble, Math.Clamp((left + right) / 2 - bubble.DesiredSize.Width / 2, 0, Math.Max(0, width - bubble.DesiredSize.Width)));
        Canvas.SetTop(bubble, 4);
    }

    private void OnPointerMoved(PointerRoutedEventArgs args)
    {
        if (picture is null) return;
        var point = args.GetCurrentPoint(plot).Position;
        if (press is { } start) {
            if (!dragging && Math.Abs(point.X - start.X) < 4) return;
            dragging = true; dragged = TimeAt(point.X);
            Dragged?.Invoke(start.Time, dragged, false);
            return;
        }
        hover = TimeAt(point.X); Hovered?.Invoke(hover); Paint();
    }

    private void OnPointerPressed(PointerRoutedEventArgs args)
    {
        var current = args.GetCurrentPoint(plot);
        if (picture is null || !current.Properties.IsLeftButtonPressed || current.Position.X < 0 || current.Position.X > PlotWidth || current.Position.Y < 0 || current.Position.Y > plot.ActualHeight) return;
        Focus(FocusState.Pointer);
        press = (current.Position.X, TimeAt(current.Position.X)); dragging = false;
        CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void OnPointerReleased(PointerRoutedEventArgs args)
    {
        if (press is not { } start) return;
        long time = TimeAt(args.GetCurrentPoint(plot).Position.X);
        // Releasing the capture reports it as lost, which must find neither a press nor a drag.
        bool stretch = dragging;
        press = null; dragging = false; ReleasePointerCapture(args.Pointer);
        if (stretch) Dragged?.Invoke(start.Time, time, true); else Pinned?.Invoke(start.Time);
    }

    private void OnWheel(PointerRoutedEventArgs args)
    {
        if (picture is null || (args.KeyModifiers & VirtualKeyModifiers.Control) == 0) return;
        int delta = args.GetCurrentPoint(plot).Properties.MouseWheelDelta;
        if (delta == 0) return;
        ZoomRequested?.Invoke(TimeAt(args.GetCurrentPoint(plot).Position.X), delta > 0 ? .8 : 1.25);
        args.Handled = true;
    }

    private void OnKey(KeyRoutedEventArgs args)
    {
        bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        switch (args.Key) {
            case VirtualKey.Left: Stepped?.Invoke(-1, shift); break;
            case VirtualKey.Right: Stepped?.Invoke(1, shift); break;
            case VirtualKey.Enter: ZoomSelectionRequested?.Invoke(); break;
            case VirtualKey.Escape: EscapePressed?.Invoke(); break;
            default: return;
        }
        args.Handled = true;
    }
}
