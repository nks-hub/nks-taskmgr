using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public enum ChartUnit { Percent, Bytes, BitsPerSecond, BytesPerSecond, Watts }

public sealed partial class ChartView
{
    // Wide enough for "1 023,9 Mbit/s"; larger text scaling still widens the auto-sized column instead of clipping the label.
    private readonly Grid scale = new() { MinWidth = 72, Margin = new Thickness(0, 0, 6, 0) };
    private readonly Grid timeline = new() { Height = 18, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock upper = Caption(), middle = Caption(), lower = Caption();
    private readonly TextBlock startTime = Caption(), endTime = Caption();
    private readonly TextBlock legend = Caption();
    private ChartUnit unit;
    private string primaryName = Loc.T("Využití"), secondaryName = Loc.T("Odesílání");
    private bool axes = true;
    private readonly record struct ChartConfiguration(string Name, ChartUnit Unit, bool Axes, string SecondaryName, bool Interactive);
    private readonly record struct AxisState(ChartUnit Unit, double Maximum, int Seconds, bool Secondary, string PrimaryName, string SecondaryName, long StartMinute, string? Notice, int Units, uint Color);
    private ChartConfiguration? configuration;
    private AxisState? axisState;

    private static TextBlock Caption() => new() {
        FontFamily = UiTypography.Font, FontSize = 11, Foreground = Display.Brush(0x95a4ad), IsHitTestVisible = false
    };

    private void BuildAxes()
    {
        foreach (var label in new[] { upper, middle, lower }) {
            label.HorizontalAlignment = HorizontalAlignment.Right; scale.Children.Add(label);
        }
        upper.VerticalAlignment = VerticalAlignment.Top;
        middle.VerticalAlignment = VerticalAlignment.Center;
        lower.VerticalAlignment = VerticalAlignment.Bottom;
        startTime.HorizontalAlignment = HorizontalAlignment.Left;
        endTime.HorizontalAlignment = HorizontalAlignment.Right;
        legend.HorizontalAlignment = HorizontalAlignment.Center;
        timeline.Children.Add(startTime); timeline.Children.Add(legend); timeline.Children.Add(endTime);
        Children.Add(scale); Children.Add(timeline); Grid.SetRow(timeline, 1); Grid.SetColumn(timeline, 1);
    }

    public void Configure(string name, ChartUnit valueUnit = ChartUnit.Percent, bool showAxes = true, string? secondName = null, bool interactive = true)
    {
        secondName ??= Loc.T("Odesílání");
        var next = new ChartConfiguration(name, valueUnit, showAxes, secondName, interactive);
        if (configuration == next) return;
        if (primaryName != name || unit != valueUnit) SeriesChanged();
        primaryName = name; secondaryName = secondName; unit = valueUnit; axes = showAxes;
        if (configuration?.Axes != showAxes) scale.Visibility = timeline.Visibility = axes ? Visibility.Visible : Visibility.Collapsed;
        if (configuration?.Interactive != interactive) { IsTabStop = interactive; IsHitTestVisible = interactive; }
        if (configuration?.Name != name)
            AutomationProperties.SetName(this, Loc.F("{0}. Šipky procházejí historii, Enter připne čas. Shift a kliknutí nebo Shift a Enter vyberou dva konce úseku. Escape výběr zruší.", name));
        configuration = next;
        UpdateAxes();
        ApplyTimeline();
    }

    private string Format(double value)
    {
        return Display.ChartValue(value, unit, maximum);
    }

    private void UpdateAxes()
    {
        if (!axes) return;
        // A long window names the moment of its left edge, to the minute; a read that failed says so in place of the legend.
        long left = now - seconds * 1_000_000_000L;
        var next = new AxisState(unit, maximum, seconds, secondary is not null, primaryName, secondaryName,
            longRange is { } history ? HistoryRange.FloorDivide(history.WallMs(left), 60_000) : 0, series is not null && canvas.ActualWidth > 0 ? longRange?.Notice(timelineOwner) : null, Display.UnitsVersion, color);
        if (axisState == next) return;
        SetAxisText(upper, Format(maximum)); SetAxisText(middle, Format(maximum / 2)); SetAxisText(lower, Format(0));
        SetAxisText(startTime, longRange is { } range ? HistoryRange.Label(seconds) + " · " + range.Moment(left, false) : seconds >= 60 ? seconds / 60 + " min" : seconds + " s");
        SetAxisText(endTime, Loc.T("nyní"));
        if (next.Notice is null && secondary is not null) ShowLineNames(); else SetAxisText(legend, next.Notice ?? "");
        axisState = next;
    }

    /// <summary>The names of the two lines, each after a dot in the colour of its line.</summary>
    private void ShowLineNames()
    {
        legend.Inlines.Clear();
        void Add(string name, Microsoft.UI.Xaml.Media.Brush? line)
        {
            if (legend.Inlines.Count > 0) legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "    " });
            legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "● ", Foreground = line });
            legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = name });
        }
        // The line itself gets its colour only when it is drawn, which is after the axes.
        Add(primaryName, Display.Brush(color)); Add(secondaryName, secondaryPath.Stroke);
    }

    private static void SetAxisText(TextBlock label, string text) { if (label.Text != text) label.Text = text; }
}
