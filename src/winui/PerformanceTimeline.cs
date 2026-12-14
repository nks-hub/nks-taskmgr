using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly SharedChartTimeline performanceTimeline = new();
    private readonly Button historicalProcessesButton = Button(Loc.T("Otevřít v Historii"));
    private readonly TextBlock timelineSelection = Label("", 11, 0x95a4ad);
    private readonly Button timelineClearButton = Button("✕");
    private readonly Grid performanceTimelinePanel = new() { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };

    private FrameworkElement BuildPerformanceTimeline()
    {
        foreach (var plot in new[] { chart, pageFile, coreOverlay, gpuDedicated, gpuShared }) plot.Timeline = performanceTimeline;
        performanceTimeline.RangeDragged += (_, _) => OpenHistoricalProcesses();
        var panel = performanceTimelinePanel;
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        timelineSelection.TextWrapping = TextWrapping.Wrap;
        timelineSelection.VerticalAlignment = VerticalAlignment.Center;
        historicalProcessesButton.Height = 25; historicalProcessesButton.Padding = new Thickness(8, 0, 8, 0);
        historicalProcessesButton.BorderThickness = new Thickness(0); historicalProcessesButton.CornerRadius = new CornerRadius(3);
        AutomationProperties.SetName(historicalProcessesButton, Loc.T("Otevřít historické procesy pro vybraný čas nebo úsek"));
        AutomationProperties.SetAutomationId(historicalProcessesButton, "historical-processes");
        ToolTipService.SetToolTip(historicalProcessesButton, Loc.T("Kliknutím do grafu připnete čas. Tažením nebo Shift+kliknutím vyberete úsek. Historický přehled je jen ke čtení."));
        historicalProcessesButton.Click += (_, _) => OpenHistoricalProcesses();
        performanceTimeline.Changed += PerformanceTimelineChanged;
        panel.Children.Add(timelineSelection);
        Grid.SetColumn(historicalProcessesButton, 1); panel.Children.Add(historicalProcessesButton);
        timelineClearButton.Height = timelineClearButton.Width = 25; timelineClearButton.Padding = new Thickness(0); timelineClearButton.BorderThickness = new Thickness(0);
        timelineClearButton.CornerRadius = new CornerRadius(3);
        AutomationProperties.SetName(timelineClearButton, Loc.T("Zpět na aktuální čas")); AutomationProperties.SetAutomationId(timelineClearButton, "timeline-clear");
        ToolTipService.SetToolTip(timelineClearButton, Loc.T("Zpět na aktuální čas"));
        timelineClearButton.Click += (_, _) => performanceTimeline.Clear();
        Grid.SetColumn(timelineClearButton, 2); panel.Children.Add(timelineClearButton);
        Closed += (_, _) => performanceTimeline.Changed -= PerformanceTimelineChanged;
        RefreshTimelineSelection(null, "", null);
        return panel;
    }

    private bool timelinePinned;

    /// <summary>A pin, a selection or their end changes what the cards under the graph belong to; moving the pointer over a graph does not.</summary>
    private void PerformanceTimelineChanged(object? sender, ChartTimelineChangedEventArgs args)
    {
        if (!performanceTimeline.State.IsPinned && !timelinePinned) return;
        if (performance && selectedResource is { } resource) RefreshConsumersOf(resource); else RefreshTimelineSelection(PinnedScope(), "", null);
    }

    /// <summary>
    /// The line under the graph while a time is pinned: what the cards below it list, for which time, and why there are none. The ways to
    /// Historie and back to the present stand beside it.
    /// </summary>
    private void RefreshTimelineSelection(HistoryScope? pinned, string caption, string? reason)
    {
        timelinePinned = pinned is not null;
        historicalProcessesButton.IsEnabled = timelinePinned;
        string text = "";
        if (pinned is { } scope) {
            text = (caption.Length > 0 ? caption : scope.Moment ? Loc.T("Připnutý čas") : Loc.T("Vybraný úsek")) + " · " + PastConsumers.Time(scope, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (performanceTimeline.State.RangeAnchorNs is not null && performanceTimeline.Interval is null) text += " · " + Loc.T("Shift+klik nastaví druhou hranici úseku");
            if (reason is { Length: > 0 }) text += " · " + reason;
        }
        if (timelineSelection.Text != text) timelineSelection.Text = text;
        // The row appears only once a time is pinned; how to pin is in the range buttons' tooltip.
        var visibility = timelinePinned ? Visibility.Visible : Visibility.Collapsed;
        if (performanceTimelinePanel.Visibility != visibility) performanceTimelinePanel.Visibility = visibility;
    }

    private void OpenHistoricalProcesses()
    {
        long start, end;
        if (performanceTimeline.Interval is { } interval) { start = interval.StartNs; end = interval.EndNs; }
        else if (performanceTimeline.State is { IsPinned: true, CursorTimeNs: { } time }) start = end = time;
        else return;
        ShowHistoricalProcesses(start, end);
    }
}
