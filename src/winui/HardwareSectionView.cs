using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace NksTaskMgr.WinUI;

/// <summary>One flat section of Sestava: a heading with a copy button, then the rows of each device. Refreshes change text, not controls.</summary>
internal sealed partial class HardwareSectionView : StackPanel
{
    private sealed record Device(StackPanel Panel, TextBlock Title, HardwareFactRows Rows);
    private readonly StackPanel devicesPanel = new() { Spacing = 12 };
    private readonly Dictionary<string, Device> devices = new(StringComparer.Ordinal);
    internal string Key { get; }
    /// <summary>Title in column 0; column 1 is free for a section control such as the CPU sensor choice; the copy button sits in column 2.</summary>
    internal Grid Heading { get; } = new() { ColumnSpacing = 8 };
    internal Button CopyButton { get; }
    /// <summary>The section shown now, or null while it is hidden.</summary>
    internal HardwareSection? Section { get; private set; }
    internal int RowCount => devices.Values.Sum(device => device.Rows.Count);

    internal HardwareSectionView(string key, string title)
    {
        Key = key; Spacing = 6;
        AutomationProperties.SetAutomationId(this, "hardware-section-" + key);
        AutomationProperties.SetName(this, title);
        Heading.ColumnDefinitions.Add(new ColumnDefinition());
        Heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var caption = HardwareFactRows.Text(title, 0xe9eef0, 13);
        caption.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; caption.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(caption, AutomationHeadingLevel.Level2);
        Heading.Children.Add(caption);
        CopyButton = new Button {
            Content = new Viewbox { Width = 14, Height = 14, Stretch = Stretch.Uniform, Child = new SymbolIcon(Symbol.Copy) },
            Width = 28, Height = 26, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = Display.Brush(0x95a4ad), VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(CopyButton, "hardware-copy-" + key);
        AutomationProperties.SetName(CopyButton, Loc.F("Kopírovat oddíl {0}", title));
        ToolTipService.SetToolTip(CopyButton, Loc.T("Zkopírovat oddíl jako text do schránky"));
        Grid.SetColumn(CopyButton, 2); Heading.Children.Add(CopyButton);
        Children.Add(Heading); Children.Add(devicesPanel);
    }

    /// <summary>Shows <paramref name="section"/>, or hides the section for null; returns true when it appeared or disappeared.</summary>
    internal bool Update(HardwareSection? section)
    {
        bool changed = (Section is null) != (section is null);
        Section = section;
        if (section is null) return changed;
        var ordered = new List<UIElement>(section.Devices.Count);
        foreach (var source in section.Devices) {
            if (!devices.TryGetValue(source.Id, out var device)) {
                var title = HardwareFactRows.Text("", 0xe9eef0, 12);
                title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.Visibility = Visibility.Collapsed;
                AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
                var panel = new StackPanel { Spacing = 4 };
                device = new Device(panel, title, new HardwareFactRows());
                panel.Children.Add(title); panel.Children.Add(device.Rows.Panel);
                devices.Add(source.Id, device);
            }
            if (device.Title.Text != source.Title) {
                device.Title.Text = source.Title;
                device.Title.Visibility = source.Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            device.Rows.Update(source.Facts);
            ordered.Add(device.Panel);
        }
        foreach (string id in devices.Keys.Where(id => !section.Devices.Any(device => device.Id == id)).ToArray()) {
            devicesPanel.Children.Remove(devices[id].Panel); devices.Remove(id);
        }
        HardwareFactRows.Arrange(devicesPanel, ordered);
        return changed;
    }

    internal HardwareFactRows? Rows(string deviceId) => devices.GetValueOrDefault(deviceId)?.Rows;

    internal UIElement? DeviceElement(string deviceId) => devices.GetValueOrDefault(deviceId)?.Panel;

    // A StackPanel has no automation peer, so without this a screen reader would get the rows without their section.
    protected override AutomationPeer OnCreateAutomationPeer() => new SectionAutomationPeer(this);

    private sealed partial class SectionAutomationPeer(HardwareSectionView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(HardwareSectionView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }
}

/// <summary>Label and value rows that keep their controls and change only the text that changed.</summary>
internal sealed class HardwareFactRows
{
    private readonly record struct Key(string Name, int Occurrence);
    private sealed record Row(Grid Line, TextBlock Value);
    private readonly Dictionary<Key, Row> rows = [];
    internal StackPanel Panel { get; } = new() { Spacing = 4 };
    internal int Count => rows.Count;

    internal void Update(IEnumerable<HardwareFact> facts)
    {
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<Key>();
        var ordered = new List<UIElement>();
        foreach (var (name, value) in facts) {
            int occurrence = occurrences.GetValueOrDefault(name);
            occurrences[name] = occurrence + 1;
            var key = new Key(name, occurrence); seen.Add(key);
            if (!rows.TryGetValue(key, out var row)) {
                var line = new Grid { ColumnSpacing = 16 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); line.ColumnDefinitions.Add(new ColumnDefinition());
                var caption = Text(name, 0x95a4ad); line.Children.Add(caption);
                // The value carries "label: value" for screen readers, so the caption stays out of the automation tree.
                AutomationProperties.SetAccessibilityView(caption, AccessibilityView.Raw);
                var reading = Text(value, 0xe9eef0);
                AutomationProperties.SetName(reading, name + ": " + value);
                Grid.SetColumn(reading, 1); line.Children.Add(reading);
                rows.Add(key, row = new Row(line, reading));
            } else if (row.Value.Text != value) {
                row.Value.Text = value; AutomationProperties.SetName(row.Value, name + ": " + value);
            }
            ordered.Add(row.Line);
        }
        foreach (var key in rows.Keys.Where(key => !seen.Contains(key)).ToArray()) {
            Panel.Children.Remove(rows[key].Line); rows.Remove(key);
        }
        Arrange(Panel, ordered);
    }

    /// <summary>Puts <paramref name="ordered"/> into <paramref name="panel"/> in that order, moving only the children that are out of place.</summary>
    internal static void Arrange(Panel panel, IReadOnlyList<UIElement> ordered)
    {
        for (int i = 0; i < ordered.Count; ++i) {
            var child = ordered[i];
            if (i < panel.Children.Count && ReferenceEquals(panel.Children[i], child)) continue;
            int old = panel.Children.IndexOf(child);
            if (old >= 0) panel.Children.RemoveAt(old);
            panel.Children.Insert(i, child);
        }
    }

    internal static TextBlock Text(string text, uint color, double size = 12) => new() {
        Text = text, FontFamily = UiTypography.Font, FontSize = size, Foreground = Display.Brush(color), TextWrapping = TextWrapping.Wrap
    };
}
