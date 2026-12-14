using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    // Name, Stav, CPU, Paměť, I/O, Síť, GPU — shared by Users and Applications so both tables line up the same way.
    internal static readonly double[] GroupColumns = [0, 96, 64, 96, 88, 88, 64];
    private static readonly string[] GroupColumnNames = ["", Loc.T("Stav"), "CPU", Loc.T("Paměť"), Loc.T("I/O"), Loc.T("Síť"), "GPU"];

    /// <summary>Builds the clickable column header of a grouped table; a click sorts by that column, numbers largest first.</summary>
    private static Grid GroupHeader(string firstName, string[] tips, List<(Button Button, TextBlock Text)> headers, Action<int> sort)
    {
        var header = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 0, 8, 0), MinHeight = 30, BorderBrush = Display.Brush(0x2c363d), BorderThickness = new Thickness(0, 0, 0, 1) };
        for (int i = 0; i < GroupColumns.Length; ++i) {
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(GroupColumns[i]) });
            string name = i == 0 ? firstName : GroupColumnNames[i];
            var text = Label(name, 11, 0x95a4ad);
            var button = new Button { Content = text, Padding = new Thickness(i == 0 ? 40 : 0, 0, 0, 0), MinHeight = 0, Height = 28,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = i >= 2 ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            int column = i;
            button.Click += (_, _) => sort(column);
            ToolTipService.SetToolTip(button, tips[i]); AutomationProperties.SetName(button, Loc.F("Řadit podle: {0}", name));
            Grid.SetColumn(button, i); header.Children.Add(button); headers.Add((button, text));
        }
        return header;
    }

    /// <summary>Writes the I/O and network heading tooltips of a grouped table again whenever the source of those values changes.</summary>
    private static void FollowSources(List<(Button Button, TextBlock Text)> headers, string ioLead) => ProcessNetwork.SourcesChanged += () => {
        ToolTipService.SetToolTip(headers[4].Button, ioLead + " " + ProcessNetwork.IoHelp);
        ToolTipService.SetToolTip(headers[5].Button, ProcessNetwork.Help);
    };

    private static void UpdateGroupHeader(List<(Button Button, TextBlock Text)> headers, string firstName, int sortColumn, bool descending)
    {
        for (int i = 0; i < headers.Count; ++i) {
            string caption = (i == 0 ? firstName : GroupColumnNames[i]) + (i == sortColumn ? (descending ? " ↓" : " ↑") : "");
            if (headers[i].Text.Text != caption) headers[i].Text.Text = caption;
        }
    }

    /// <summary>Applies the shared row template; the network column stays visible and shows "—" while nothing measures it.</summary>
    private void ConfigureGroupList(ListView list, GroupLines items)
    {
        list.ItemTemplate = (DataTemplate)groupTemplates["GroupLine"]; list.ItemsSource = items;
        // Live inserts and removals would otherwise slide every row below them each refresh.
        list.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection();
        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(Control.MinHeightProperty, 0d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        list.ItemContainerStyle = style;
        list.ContainerContentChanging += (_, args) => {
            if (args.InRecycleQueue || args.Item is not GroupLine line) return;
            AutomationProperties.SetName(args.ItemContainer, line.Accessible); line.Container = args.ItemContainer as ListViewItem;
            if (args.ItemContainer.ContentTemplateRoot is Grid { Children.Count: GroupValueCells + 2 } grid) {
                var cells = new TextBlock[GroupValueCells];
                for (int i = 0; i < cells.Length; ++i) { if (grid.Children[2 + i] is TextBlock cell) cells[i] = cell; else return; }
                line.SetValueCells(cells);
            }
        };
        Appearance.Changed += () => { foreach (var line in items) line.MuteValues(true); };
    }

    // CPU, memory, I/O, network and GPU: the cells after the name and the state in the row template.
    private const int GroupValueCells = 5;

    /// <summary>Received and sent totals of the measured rows as a tooltip line; empty when no row has a network measurement.</summary>
    internal static string NetworkTip(IEnumerable<ProcessRow> rows)
    {
        double received = 0, sent = 0; bool known = false, partial = false, split = true;
        foreach (var row in rows) {
            if (row.Ended || row.Stale || row.NetworkRate is not { } rate) continue;
            received += rate.ReceivedPerSecond; sent += rate.SentPerSecond; known = true; partial |= row.Network.Partial; split &= rate.Split;
        }
        return known ? "\n" + new ProcessNetworkRate(sent, received, 0, split).Detail(partial ? "≥ " : "") : "";
    }

    internal static string DiskText(ProcessRow row, out double value)
    {
        bool measured = row.ReadIo.State == SampleState.Valid && row.WriteIo.State == SampleState.Valid;
        value = measured ? row.ReadIo.Value + row.WriteIo.Value : -1;
        return row.Ended || row.Stale ? row.ReadText
            : measured ? Display.MegabytesPerSecond(value)
            : Display.Metric(row.ReadIo.State != SampleState.Valid ? row.ReadIo : row.WriteIo, Display.MegaRateUnit, Display.Mega);
    }
}

/// <summary>Application names like Task Manager shows them: the executable's file description, read once per image off the UI thread.</summary>
internal static class ApplicationNames
{
    private static readonly ConcurrentDictionary<ProcessKey, string> names = new();
    private static readonly ConcurrentDictionary<ProcessKey, byte> pending = new();

    /// <summary>Returns the cached description, or null while it is read; <paramref name="ready"/> runs on the UI thread when it arrives.</summary>
    internal static string? Get(ProcessRow row, Microsoft.UI.Dispatching.DispatcherQueue dispatcher, Action ready)
    {
        if (names.TryGetValue(row.Key, out var name)) return name;
        if (!pending.TryAdd(row.Key, 0)) return null;
        var key = row.Key; string fallback = row.Name;
        _ = Task.Run(() => {
            string value = fallback.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fallback[..^4] : fallback;
            try {
                if (ProcessIcons.ImagePath(key) is { } path && FileVersionInfo.GetVersionInfo(path).FileDescription is { Length: > 0 } description)
                    value = description.Trim();
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            names[key] = value; pending.TryRemove(key, out _);
            dispatcher.TryEnqueue(() => ready());
        });
        return null;
    }
}
