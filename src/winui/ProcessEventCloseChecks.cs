using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public static partial class WinUiChecks
{
    /// <summary>The production events window over a fixed timeline, and the capture owner without a started ETW session.</summary>
    private static void ProcessEventsWindowAndCapture()
    {
        var now = new DateTimeOffset(new DateTime(2026, 3, 1, 9, 30, 0, DateTimeKind.Local));
        var timeline = new ProcessTimeline(_ => "tool.exe --flag", () => now);
        var system = TimelineSeen(1, 0, "System", now.AddDays(-1));
        timeline.Observe([system]);
        now = now.AddSeconds(1);
        timeline.Observe([system, TimelineSeen(20, 1, "tool.exe", now)]);
        now = now.AddSeconds(1);
        timeline.Observe([system]);

        var capture = new ProcessCapture(DispatcherQueue.GetForCurrentThread(), timeline, () => (0L, default(BootIdentifier), SampleState.Unavailable));
        var closing = capture.StopForCloseAsync();
        Require(!capture.Active && closing.IsCompletedSuccessfully && closing.GetAwaiter().GetResult() && capture.State == ProcessEventMonitorState.Idle && !capture.NeedsCleanup,
            "A capture that never started waited for cleanup or reported a session.");
        capture.Dispose();

        var window = new ProcessEventsWindow(timeline, null);
        try {
            Require(window.Rows.Count == 2 && window.Rows[0].EventText == Loc.T("Ukončen") && window.Rows[0].CommandText == "tool.exe --flag" && window.Rows[0].ParentText == "System (1)",
                "The events window did not show the timeline with command line and parent.");
            var kinds = EventsWindowElement<ComboBox>(window.Content, "events-kind");
            var search = EventsWindowElement<TextBox>(window.Content, "events-filter");
            kinds.SelectedIndex = 1; window.Refresh(true);
            Require(window.Rows.Count == 1 && window.Rows[0].EventText == Loc.T("Spuštěn"), "The started filter did not show only starts.");
            kinds.SelectedIndex = 3; window.Refresh(true);
            Require(window.Rows.Count == 0, "The repeated filter showed a process that was started once.");
            kinds.SelectedIndex = 0; search.Text = "--flag"; window.Refresh(true);
            Require(window.Rows.Count == 2, "Searching the command line did not find the process.");
            search.Text = "zzz"; window.Refresh(true);
            Require(window.Rows.Count == 0, "Searching for an unknown text kept rows.");
            search.Text = ""; window.Refresh(true);
            Require(window.Rows.Count == 2, "Clearing the search did not bring the rows back.");
            // An elevated process drops the switch of this run (see LaunchArguments.Filter), so the window is always the one of a standard user.
            string watching = Loc.F("Sleduji od {0}.", "09:30:00") + " ";
            Require(EventsWindowElement<TextBlock>(window.Content, "events-status").Text == watching + Loc.T("Bez práv správce nejsou vidět návratové kódy a procesy, které skončily do asi jedné sekundy po spuštění."),
                "The status line did not say plainly what the timeline misses without ETW.");
            Require(ProcessEventsWindow.StatusText(timeline.ObservingSince, true, "x") == watching + Loc.T("Běží i sledování ETW, takže znám návratové kódy a zachytím i velmi krátké procesy.")
                && ProcessEventsWindow.StatusText(timeline.ObservingSince, false, "x") == watching + Loc.F("Sledování ETW neběží ({0}), proto chybí návratové kódy a velmi krátké procesy.", "x"),
                "The status line of an administrator did not name the running capture, or the reason why it does not run.");
            var elevate = EventsWindowElement<Button>(window.Content, "events-elevate");
            Require(elevate.Visibility == Visibility.Collapsed, "The restart as administrator was offered before the main window gave it something to do.");
            window.RequestElevation = () => { };
            Require(elevate.Visibility == Visibility.Visible, "The restart as administrator waited for the next refresh of the window.");

            var revealed = new List<ProcessKey>();
            window.RevealProcess = key => { revealed.Add(key); return true; };
            Require(window.BuildMenu(window.Rows[0]).Items.Count == 1 && window.BuildMenu(window.Rows[1]).Items.Count == 1, "A process that ended offered to be shown in Procesy.");
            timeline.Observe([system, TimelineSeen(21, 1, "live.exe", now)]);
            var liveRows = ProcessEventRow.Build(timeline.Entries, ProcessEventFilter.Started, "live", new());
            Require(liveRows.Count == 1, "A process that started was not listed as one start.");
            var liveRow = liveRows[0];
            var liveMenu = window.BuildMenu(liveRow);
            Require(liveMenu.Items.Count == 2 && liveMenu.Items[1] is MenuFlyoutItem { Text: var text } && text == Loc.T("Zobrazit v Procesech"), "A live process did not offer to be shown in Procesy.");
            new Microsoft.UI.Xaml.Automation.Peers.MenuFlyoutItemAutomationPeer((MenuFlyoutItem)liveMenu.Items[1]).Invoke();
            Require(revealed.Count == 1 && revealed[0] == liveRow.Entry.Key, "Show in Procesy did not pass the identity of the live process.");
        } finally { window.Close(); }

        App.Trace("Process events window checks passed: rows, filters, search, status line, restart offer, menu, capture without ETW");
    }

    private static T EventsWindowElement<T>(DependencyObject root, string automationId) where T : FrameworkElement
    {
        var pending = new Stack<DependencyObject>(); pending.Push(root);
        while (pending.TryPop(out var item)) {
            if (item is T found && AutomationProperties.GetAutomationId(found) == automationId) return found;
            if (item is Panel panel) foreach (var child in panel.Children) pending.Push(child);
            else if (item is ContentControl { Content: DependencyObject content }) pending.Push(content);
            else if (item is Border { Child: { } borderChild }) pending.Push(borderChild);
        }
        throw new InvalidOperationException("The production events window is missing " + automationId + ".");
    }
}
