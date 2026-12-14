using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;
using Windows.Foundation;

namespace NksTaskMgr.WinUI;

/// <summary>What the search box and the status bar say about a table that is filtered by the search.</summary>
internal static class TableState
{
    /// <summary>Shortcut shown at the right end of the empty search box; key names are not translated.</summary>
    internal const string SearchShortcut = "Ctrl+F";

    /// <summary>Placeholder of the search box in a view whose table the search filters; null where the search is not shown.</summary>
    internal static string? SearchPlaceholder(DesktopView view) => view switch {
        DesktopView.Processes => Loc.T("Hledat proces nebo PID"),
        DesktopView.Applications => Loc.T("Hledat aplikaci nebo proces"),
        DesktopView.Services => Loc.T("Hledat službu, účet, PID nebo poznámku"),
        DesktopView.Startup => Loc.T("Hledat název nebo poznámku"),
        DesktopView.Connections => Loc.T("Hledat proces, adresu nebo port"),
        DesktopView.AppHistory => Loc.T("Hledat proces v záznamu nebo PID"),
        _ => null
    };

    /// <summary>Accessible name of the search box; it says so while the box filters the table.</summary>
    internal static string SearchName(string placeholder, bool filtered) => filtered ? Loc.F("{0}, filtr je aktivní", placeholder) : placeholder;

    /// <summary>The shortcut hint is shown only in a visible, empty box without focus whose placeholder leaves room for it.</summary>
    internal static bool HintShown(bool shown, bool empty, bool focused, bool fits) => shown && empty && !focused && fits;

    /// <summary>True when the placeholder, which starts <paramref name="start"/> DIP from the left edge, ends at least 6 DIP before the hint.</summary>
    internal static bool HintFits(double start, double placeholder, double hint, double hintMargin, double box) => start + placeholder + 6 + hint + hintMargin <= box;

    /// <summary>Process part of the status bar; with <paramref name="shown"/> it reads "N z M" because the search filters the table.</summary>
    internal static string ProcessFooter(string state, int? shown, int all, string age) => shown is int part
        ? Loc.F("{0} · {1} z {2} procesů · stáří {3}", state, part, all, age) : Loc.F("{0} · {1} procesů · stáří {2}", state, all, age);

    /// <summary>Service part of the status bar; with <paramref name="shown"/> it reads "N z M" because the search filters the list.</summary>
    internal static string ServiceFooter(string state, int? shown, int all, string age) => shown is int part
        ? Loc.F("{0} · {1} z {2} služeb · stáří {3}", state, part, all, age) : Loc.F("{0} · {1} služeb · stáří {2}", state, all, age);

    /// <summary>Connection part of the status bar; with <paramref name="shown"/> it reads "N z M" because the search or a filter hides rows.</summary>
    internal static string ConnectionFooter(string state, int? shown, int all, string age) => shown is int part
        ? Loc.F("{0} · {1} z {2} řádků · stáří {3}", state, part, all, age) : Loc.F("{0} · {1} řádků · stáří {2}", state, all, age);

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var filtering = new[] { DesktopView.Processes, DesktopView.Applications, DesktopView.Services, DesktopView.Startup, DesktopView.Connections, DesktopView.AppHistory };
        foreach (var view in Enum.GetValues<DesktopView>())
            Require(SearchPlaceholder(view) is { Length: > 0 } == filtering.Contains(view), "A view without a searched table got a search placeholder, or a searched one got none: " + view);
        Require(filtering.Select(SearchPlaceholder).Distinct().Count() == filtering.Length, "Two searched views share one placeholder.");
        string placeholder = SearchPlaceholder(DesktopView.Processes)!, named = SearchName(placeholder, true);
        Require(SearchName(placeholder, false) == placeholder && named != placeholder && named.StartsWith(placeholder, StringComparison.Ordinal),
            "The accessible name of the search box does not tell a filtering box from an idle one.");
        Require(HintShown(true, true, false, true) && !HintShown(false, true, false, true) && !HintShown(true, false, false, true)
            && !HintShown(true, true, true, true) && !HintShown(true, true, false, false), "The shortcut hint shows in a hidden, filled, focused or too narrow box.");
        Require(HintFits(11, 120, 34, 8, 220) && HintFits(11, 161, 34, 8, 220) && !HintFits(11, 162, 34, 8, 220), "The shortcut hint may cover the placeholder.");
        static bool Ordered(string text, params string[] parts)
        {
            int at = 0;
            foreach (string part in parts) { at = text.IndexOf(part, at, StringComparison.Ordinal); if (at < 0) return false; at += part.Length; }
            return true;
        }
        foreach (var footer in new Func<string, int?, int, string, string>[] { ProcessFooter, ServiceFooter, ConnectionFooter }) {
            string all = footer("STATE", null, 245, "AGE"), part = footer("STATE", 7, 245, "AGE");
            Require(Ordered(all, "STATE", "245", "AGE") && !all.Contains('7') && Ordered(part, "STATE", "7", "245", "AGE") && part != all,
                "The status bar does not tell a filtered table from a whole one: " + all + " / " + part);
        }
        Require(ProcessTable.SortMark(false, true, true) == "" && ProcessTable.SortMark(true, false, true) == " ↓" && ProcessTable.SortMark(true, false, false) == " ↑"
            && ProcessTable.SortMark(true, true, true) == ProcessTable.HeldMark && ProcessTable.SortMark(true, true, false) == ProcessTable.HeldMark
            && ProcessTable.HeldMark.StartsWith(' ') && ProcessTable.HeldMark.Trim().Length == 1, "The sorted heading does not show the held order.");
    }
}

public sealed partial class MainWindow
{
    private readonly Grid searchHost = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    // Drawn over the box, so the accent stays visible in every visual state of the text box.
    private readonly Border searchMark = new() { BorderBrush = Display.Brush(0xedc08b), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
        IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock searchHint = Label(TableState.SearchShortcut, 11, 0x95a4ad);
    private string searchHintPlaceholder = "";
    private bool searchFocused, searchFiltered, searchHintFits;

    /// <summary>Wraps the search box with the mark of an active filter and the shortcut hint; neither takes pointer input.</summary>
    private Grid SearchHost()
    {
        searchHint.HorizontalAlignment = HorizontalAlignment.Right; searchHint.VerticalAlignment = VerticalAlignment.Center;
        searchHint.Margin = new Thickness(0, 0, 8, 1); searchHint.IsHitTestVisible = false; searchHint.Visibility = Visibility.Collapsed;
        // The hint repeats the accelerator key the box already exposes, so a screen reader skips it.
        AutomationProperties.SetAccessibilityView(searchHint, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        searchHost.Children.Add(search); searchHost.Children.Add(searchMark); searchHost.Children.Add(searchHint);
        search.GotFocus += (_, _) => { searchFocused = search.FocusState != FocusState.Unfocused; UpdateSearchState(false); };
        search.LostFocus += (_, _) => { searchFocused = search.FocusState != FocusState.Unfocused; UpdateSearchState(false); };
        return searchHost;
    }

    /// <summary>
    /// Shows whether the search filters the table of the current view: the accent border, the accessible name and the "N z M" count
    /// of the status bar. The shortcut hint is shown while the box is empty and unfocused. Visual properties are written only when they change.
    /// </summary>
    private void UpdateSearchState(bool typed)
    {
        bool shown = search.Visibility == Visibility.Visible;
        if (searchHost.Visibility != search.Visibility) searchHost.Visibility = search.Visibility;
        string text = search.Text, placeholder = search.PlaceholderText;
        bool filtered = shown && text.Length > 0;
        var mark = filtered ? Visibility.Visible : Visibility.Collapsed;
        if (searchMark.Visibility != mark) searchMark.Visibility = mark;
        if (shown && searchHintPlaceholder != placeholder) {
            searchHintPlaceholder = placeholder;
            // Border and left padding of the box put the placeholder 11 DIP from its left edge.
            searchHintFits = TableState.HintFits(11, TextWidth(placeholder, search.FontSize), TextWidth(TableState.SearchShortcut, searchHint.FontSize), searchHint.Margin.Right, search.Width);
        }
        var hint = TableState.HintShown(shown, text.Length == 0, searchFocused, searchHintFits) ? Visibility.Visible : Visibility.Collapsed;
        if (searchHint.Visibility != hint) searchHint.Visibility = hint;
        if (shown) {
            string name = TableState.SearchName(placeholder, filtered);
            if (AutomationProperties.GetName(search) != name) AutomationProperties.SetName(search, name);
        }
        // The status bar is a once-a-second text; a changed filter brings its count forward to the next tick.
        if (typed || searchFiltered != filtered) nextSecondTick = 0;
        searchFiltered = filtered;
    }

    private static double TextWidth(string text, double size)
    {
        var probe = new TextBlock { Text = text, FontSize = size, FontFamily = UiTypography.Font };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    /// <summary>Live processes the search leaves in the shown table; null while the search does not filter a process table.</summary>
    private int? SearchedProcesses()
    {
        if (!searchFiltered) return null;
        int count = 0;
        if (view == DesktopView.Applications) { foreach (var group in model.Applications.Visible) count += group.Members.Length; }
        else if (view == DesktopView.Processes) { foreach (var row in model.VisibleProcesses) if (!row.Ended) ++count; }
        else return null;
        return count;
    }

    private string ProcessesFooter() => TableState.ProcessFooter(model.Paused ? Loc.T("Pozastaveno") : Loc.T("Živá data"), SearchedProcesses(), model.Processes.Count,
        Display.Number((NativeMonitor.MonotonicNowNs - model.ProcessTime) / 1_000_000_000d, " s")) + HiddenSystemNote();
}
