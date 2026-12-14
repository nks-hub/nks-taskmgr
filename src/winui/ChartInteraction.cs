using Microsoft.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Line = Microsoft.UI.Xaml.Shapes.Line;

namespace NksTaskMgr.WinUI;

public sealed partial class ChartView
{
    private readonly Line cursor = new() { Stroke = Display.Brush(0xe9eef0), StrokeThickness = 1, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly TextBlock reading = Caption();
    private readonly Border readout = new() { Background = Display.Brush(0x12181c), BorderBrush = Display.Brush(0x52616a), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 5, 8, 5), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Line hoverMark = new() { Stroke = Display.Brush(0x95a4ad), StrokeThickness = 1, StrokeDashArray = [3, 3], Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private long? cursorTime;
    private bool pinned;
    private (double X, long Time)? dragStart;

    private void BuildInteraction()
    {
        reading.Foreground = Display.Brush(0xe9eef0); reading.TextWrapping = TextWrapping.Wrap;
        readout.Child = reading;
        BuildTimeline();
        canvas.Children.Add(cursor); canvas.Children.Add(hoverMark); canvas.Children.Add(readout);
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
        PointerMoved += (_, args) => {
            var point = args.GetCurrentPoint(canvas).Position;
            if (dragStart is { } start && GraphUx.IsDrag(point.X - start.X)) {
                EffectiveTimeline.Drag(timelineOwner, start.Time, TimeAt(Math.Clamp(point.X, 0, canvas.ActualWidth)));
                return;
            }
            if (!InPlot(point)) { EffectiveTimeline.Leave(timelineOwner); return; }
            EffectiveTimeline.Hover(timelineOwner, TimeAt(point.X));
        };
        PointerExited += (_, _) => { if (FocusState != FocusState.Keyboard) EffectiveTimeline.Leave(timelineOwner); };
        PointerPressed += (_, args) => {
            var point = args.GetCurrentPoint(canvas).Position;
            var buttons = args.GetCurrentPoint(canvas).Properties;
            if (!InPlot(point) || buttons.IsMiddleButtonPressed) return;
            Focus(FocusState.Pointer);
            long time = TimeAt(point.X);
            // The menu of the graph acts on a time, so the right button pins the time it was pressed at, unless a range is selected.
            if (buttons.IsRightButtonPressed) {
                if (EffectiveTimeline.Interval is null && !(pinned && cursorTime == time)) EffectiveTimeline.SelectCursor(timelineOwner, time, true);
                return;
            }
            if ((args.KeyModifiers & VirtualKeyModifiers.Shift) != 0) EffectiveTimeline.SelectRangePoint(timelineOwner, time);
            else { EffectiveTimeline.SelectCursor(timelineOwner, time, !pinned); dragStart = (point.X, time); CapturePointer(args.Pointer); }
            args.Handled = true;
        };
        PointerReleased += (_, args) => {
            bool dragged = dragStart is not null && EffectiveTimeline.IsSource(timelineOwner);
            dragStart = null; ReleasePointerCapture(args.Pointer);
            if (dragged) EffectiveTimeline.FinishDrag();
        };
        PointerCaptureLost += (_, _) => dragStart = null;
        GotFocus += (_, _) => {
            if (FocusState != FocusState.Keyboard) return;
            if (cursorTime is not null) EffectiveTimeline.Focus(timelineOwner);
            else if (HistoryBounds(out _, out long end)) EffectiveTimeline.Hover(timelineOwner, end);
        };
        LostFocus += (_, _) => EffectiveTimeline.Leave(timelineOwner);
        KeyDown += OnChartKey;
    }

    /// <summary>Pins (or unpins) the hovered time, or the newest sample when nothing is hovered; with range it marks one end of an interval.</summary>
    private bool Activate(bool range)
    {
        long? time = cursorTime;
        if (time is null && HistoryBounds(out _, out long end)) time = end;
        if (time is null) return false;
        if (range) EffectiveTimeline.SelectRangePoint(timelineOwner, time.Value);
        else EffectiveTimeline.SelectCursor(timelineOwner, time.Value, !pinned);
        return true;
    }

    // A Grid has no automation peer, so without this the chart and its name were invisible to screen readers and UI Automation.
    protected override AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this);

    private sealed partial class ChartAutomationPeer(ChartView owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override string GetClassNameCore() => nameof(ChartView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsKeyboardFocusableCore() => owner.IsTabStop;
        protected override object? GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.Invoke && owner.IsTabStop ? this : base.GetPatternCore(pattern);
        public void Invoke() { if (owner.IsTabStop) owner.Activate(false); }
    }

    private void OnChartKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) EffectiveTimeline.Clear();
        else if (args.Key == VirtualKey.Enter || args.Key == VirtualKey.Space) {
            if (!Activate((InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0)) return;
        }
        else if (args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End) {
            if (!HistoryBounds(out long start, out long end)) return;
            long current = Math.Clamp(cursorTime ?? end, start, end);
            // One sample at a time; in a long window one bucket.
            long step = longRange?.StepNs ?? 1_000_000_000L;
            long time = args.Key == VirtualKey.Home ? start : args.Key == VirtualKey.End ? end : args.Key == VirtualKey.Left
                ? current - Math.Min(step, current - start) : current + Math.Min(step, end - current);
            EffectiveTimeline.Navigate(timelineOwner, time);
        } else return;
        args.Handled = true;
    }

    /// <summary>Puts a swatch in the colour of its line before each reading of the overlay, so that a name in the readout can be found in the graph.</summary>
    private void ShowLegend(string text, List<uint> colors)
    {
        reading.Inlines.Clear();
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; ++i) {
            if (i > 0) reading.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
            if (i < colors.Count) reading.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "● ", Foreground = Display.Brush(colors[i]) });
            reading.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = lines[i] });
        }
    }

    private void HideCursor() => cursor.Visibility = readout.Visibility = Visibility.Collapsed;

    private void UpdateCursor()
    {
        var hover = pinned ? EffectiveTimeline.PinnedHover : null;
        UpdatePin(hover is { } here && ReferenceEquals(here.Owner, timelineOwner));
        UpdateHoverMark(hover);
    }

    /// <summary>The text of the readout and of the help of the chart at a time; <paramref name="state"/> says what a click does there.</summary>
    private string Describe(long time, string state, out List<uint>? legend, out (long Time, Metric Value)? sample)
    {
        sample = series?.At(time);
        // A disk is named by its letter, which ends with a colon of its own.
        string text = primaryName.TrimEnd(':') + ": " + Reading(series, time, sample);
        if (secondary is not null) text += "\n" + secondaryName + ": " + Reading(secondary, time, secondary.At(time));
        legend = null;
        if (overlays.Count > 0) {
            var found = sample;
            var readings = overlays.Select((item, index) => (item.Name, Series: overlaySeries[index], Sample: overlaySeries[index].At(time), item.Color)).Append((primaryName, series!, found, color))
                .OrderByDescending(item => item.Item3?.Value.State == SampleState.Valid ? item.Item3.Value.Value.Value : -1).Take(5).ToList();
            legend = [.. readings.Select(item => item.Item4)];
            text = string.Join("\n", readings.Select(item => item.Item1 + ": " + Reading(item.Item2, time, item.Item3)));
            if (overlays.Count >= 5) text += "\n" + Loc.F("5 nejvytíženějších z {0}", overlays.Count + 1);
        }
        text += "\n" + Ago(sample?.Time ?? time) + " · " + state;
        // A point of a long window is an average over many samples, which have no single source.
        if (sample is { } observed && longRange is null) text += "\n" + Loc.F("Zdroj primárního vzorku: {0}", MeasurementText.Source(observed.Value.Source));
        text += "\n" + Loc.F("Čas: {0}", Clock(sample?.Time ?? time));
        if (EffectiveTimeline.Interval is { } range)
            text += "\n" + Loc.F("Úsek: {0} – {1} · {2}", Clock(range.StartNs), Clock(range.EndNs),
                longRange is null ? Display.Number(range.DurationNs / 1_000_000_000d, " s") : HistoryRange.Duration(range.DurationNs / 1_000_000));
        else if (EffectiveTimeline.State.RangeAnchorNs is { } anchor)
            text += "\n" + Loc.F("První konec: {0} · Shift+klik nebo Shift+Enter vybere druhý.", Clock(anchor));
        return text;
    }

    private double FractionOf(long time) => (time - (double)renderedAt + seconds * 1_000_000_000d) / (seconds * 1_000_000_000d);

    /// <summary>The line of the pinned time, or of the time under the keyboard or the pointer while nothing is pinned, and its readout on the chart it came from.</summary>
    private void UpdatePin(bool hoverHere)
    {
        if (cursorTime is not { } time) {
            HideCursor(); AutomationProperties.SetHelpText(this, Loc.T("Čas není vybraný. Shift+klik nebo Shift+Enter vybere dva konce úseku.")); return;
        }
        if (canvas.ActualWidth <= 0) { HideCursor(); return; }
        double fraction = FractionOf(time);
        if (fraction < 0 || fraction > 1) {
            HideCursor(); AutomationProperties.SetHelpText(this, Loc.F("Vybraný čas {0} je mimo zobrazenou historii tohoto grafu.", Clock(time))); return;
        }
        string text = Describe(time, pinned ? Loc.T("připnuto") : Loc.T("kliknutím připnout"), out var legend, out var sample);
        AutomationProperties.SetHelpText(this, text);
        double x = fraction * canvas.ActualWidth;
        cursor.X1 = cursor.X2 = x; cursor.Y1 = 0; cursor.Y2 = canvas.ActualHeight;
        cursor.Visibility = Visibility.Visible;
        if (hoverHere || !EffectiveTimeline.IsSource(timelineOwner) && FocusState != FocusState.Keyboard) { readout.Visibility = Visibility.Collapsed; return; }
        PlaceReadout(time, x, text, legend, sample, pinned ? " · " + Loc.T("připnuto") : "");
    }

    /// <summary>While a time is pinned the pointer still reads the graph: a thin line at its time and the readout of the chart it is over; the pin and what hangs on it stay.</summary>
    private void UpdateHoverMark((long Time, object Owner)? hover)
    {
        if (hover is not { } mark || canvas.ActualWidth <= 0) { hoverMark.Visibility = Visibility.Collapsed; return; }
        double fraction = FractionOf(mark.Time);
        if (fraction < 0 || fraction > 1) { hoverMark.Visibility = Visibility.Collapsed; return; }
        double x = fraction * canvas.ActualWidth;
        hoverMark.X1 = hoverMark.X2 = x; hoverMark.Y1 = 0; hoverMark.Y2 = canvas.ActualHeight;
        hoverMark.Visibility = Visibility.Visible;
        if (!ReferenceEquals(mark.Owner, timelineOwner)) return;
        string text = Describe(mark.Time, Loc.T("kliknutím zrušit připnutí"), out var legend, out var sample);
        PlaceReadout(mark.Time, x, text, legend, sample, "");
    }

    private void PlaceReadout(long time, double x, string text, List<uint>? legend, (long Time, Metric Value)? sample, string stateShort)
    {
        bool compact = canvas.ActualHeight < 140;
        reading.Text = compact ? primaryName + ": " + Reading(series, time, sample)
            + (secondary is null ? "" : " · " + secondaryName + ": " + Reading(secondary, time, secondary.At(time))) + stateShort : text;
        if (legend is not null && !compact) ShowLegend(text, legend);
        reading.MaxLines = compact ? secondary is null ? 1 : 2 : 6; reading.FontSize = 11;
        reading.TextTrimming = TextTrimming.CharacterEllipsis;
        readout.Padding = compact ? new Thickness(4, 1, 4, 1) : new Thickness(8, 5, 8, 5);
        readout.MaxHeight = compact ? Math.Max(1, canvas.ActualHeight / (secondary is null ? 3 : 2)) : Math.Max(40, canvas.ActualHeight * .65);
        readout.MaxWidth = Math.Max(1, canvas.ActualWidth - 8);
        // A collapsed element measures to nothing, and the readout would then run out of the graph at its right edge.
        readout.Visibility = Visibility.Visible;
        readout.Measure(new Size(readout.MaxWidth, double.PositiveInfinity));
        Canvas.SetLeft(readout, Math.Clamp(x + 10, 0, Math.Max(0, canvas.ActualWidth - readout.DesiredSize.Width)));
        Canvas.SetTop(readout, 4);
    }
}
