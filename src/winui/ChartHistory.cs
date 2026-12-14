using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace NksTaskMgr.WinUI;

/// <summary>What a chart does differently for a window longer than memory holds: where its lines come from, how it names moments and how it marks gaps.</summary>
public sealed partial class ChartView
{
    private const int MaximumGapBands = 48;
    // Set while the chart draws a long window; the series it holds are then the joined ones.
    private HistoryRanges? longRange;
    // The series from memory that the picture on screen was asked for, whatever it is drawn from.
    private HistorySeries? drawnFrom, drawnFromSecond;
    // The joined overlays of the pass being resolved; they replace the drawn ones only when all of them are ready.
    private HistorySeries[] overlayScratch = [];
    private readonly List<Rectangle> gapBands = [];
    private readonly SolidColorBrush gapBrush = new(ThemePalette.Color(0x95a4ad, 48));
    private int gapBandIndex;

    private void BuildGaps() => gapBandIndex = horizontal.Count + vertical.Count;

    private void PaintGaps() => gapBrush.Color = ThemePalette.Color(0x95a4ad, 48);

    /// <summary>
    /// Swaps the series from memory for the ones joined with the history on disk. False while any of them is still being
    /// read: nothing of the chart changes then. Every series is asked for, also after the first that is not ready, so that
    /// one read brings them all.
    /// </summary>
    private bool ResolveSeries(HistoryRanges? history, ref HistorySeries? value, ref HistorySeries? upload)
    {
        if (history is null) {
            for (int i = 0; i < overlaySeries.Length; ++i) overlaySeries[i] = overlays[i].History;
            return true;
        }
        bool ready = history.Resolve(ref value);
        ready &= history.Resolve(ref upload);
        if (overlayScratch.Length != overlaySeries.Length) overlayScratch = new HistorySeries[overlaySeries.Length];
        for (int i = 0; i < overlayScratch.Length; ++i) {
            HistorySeries? overlay = overlays[i].History;
            ready &= history.Resolve(ref overlay);
            overlayScratch[i] = overlay!;
        }
        if (ready) (overlaySeries, overlayScratch) = (overlayScratch, overlaySeries);
        return ready;
    }

    /// <summary>Empties the plot while the series of another device or engine are being read.</summary>
    private void ClearPicture()
    {
        if (series is null && secondary is null && drawnFrom is null && drawnFromSecond is null) return;
        SeriesChanged();
        series = secondary = drawnFrom = drawnFromSecond = null; rendered = null;
        areaPath.Data = linePath.Data = secondaryPath.Data = null;
        foreach (var path in overlayPaths) path.Data = null;
        UpdateGaps(); ApplyTimeline();
    }

    /// <summary>Shades the stretches of a long window in which nothing was recorded, so that they are not read as zero.</summary>
    private void UpdateGaps()
    {
        int shown = 0;
        if (longRange is { } history && series is not null && canvas.ActualWidth > 0 && canvas.ActualHeight > 0) {
            long toMs = history.WallMs(renderedAt), fromMs = toMs - seconds * 1000L;
            foreach (var segment in history.Gaps(series)) {
                if (shown == MaximumGapBands) break;
                if (HistoryGaps.Band(segment, fromMs, toMs, canvas.ActualWidth) is not { } band) continue;
                if (shown == gapBands.Count) {
                    var added = new Rectangle { Fill = gapBrush, IsHitTestVisible = false };
                    // Below the lines of the graph and above its grid.
                    canvas.Children.Insert(gapBandIndex + shown, added); gapBands.Add(added);
                }
                var rectangle = gapBands[shown++];
                Canvas.SetLeft(rectangle, band.Left); Canvas.SetTop(rectangle, 0);
                rectangle.Width = band.Width; rectangle.Height = canvas.ActualHeight;
                if (rectangle.Visibility != Visibility.Visible) rectangle.Visibility = Visibility.Visible;
            }
        }
        for (int i = shown; i < gapBands.Count; ++i) if (gapBands[i].Visibility != Visibility.Collapsed) gapBands[i].Visibility = Visibility.Collapsed;
    }

    /// <summary>A moment of the chart as the readout names it: date and time for a long window, time to the millisecond otherwise.</summary>
    private string Clock(long monotonicNs) => longRange is { } history ? history.Moment(monotonicNs)
        : DateTime.Now.AddTicks(-(NativeMonitor.MonotonicNowNs - monotonicNs) / 100).ToString(Loc.Culture.DateTimeFormat.LongTimePattern.Replace("ss", "ss.fff", StringComparison.Ordinal), Loc.Culture);

    /// <summary>How far back a moment lies, in the units that fit the window.</summary>
    private string Ago(long monotonicNs) => longRange is null ? Loc.F("před {0} s", Display.Number(Math.Max(0, (now - monotonicNs) / 1_000_000_000d), ""))
        : Loc.F("před {0}", HistoryRange.Duration((now - monotonicNs) / 1_000_000));

    /// <summary>
    /// What one line reads at the cursor. In a long window a point is the average of its bucket and carries the highest
    /// sample beside it; where there is no point, the reason of the gap stands in its place.
    /// </summary>
    private string Reading(HistorySeries? source, long time, (long Time, Metric Value)? item)
    {
        if (item is not { } sample)
            return longRange?.GapAt(source, time, longRange.StepNs / 2) is { } gap ? HistoryGaps.Reason(gap.Reason) : Loc.T("Bez vzorku");
        if (sample.Value.State != SampleState.Valid) return Display.Metric(sample.Value, "");
        return source?.Peak(sample.Time) is { } peak ? Loc.F("Ø {0} · max {1}", Format(sample.Value.Value), Format(peak)) : Format(sample.Value.Value);
    }
}
