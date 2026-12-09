using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly ScrollViewer hardwarePage = new() { Visibility = Visibility.Collapsed, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 20, 0) };
    private readonly Grid hardwareColumns = new();
    private readonly StackPanel[] hardwareColumnPanels = [new() { Spacing = 22 }, new() { Spacing = 22 }];
    private readonly Dictionary<string, HardwareSectionView> hardwareSections = new(StringComparer.Ordinal);
    private readonly CapabilityPanel capabilities = new();
    private readonly TextBlock hardwareSummary = Label("", 14, 0xe9eef0);
    private readonly Button hardwareCopy = Button(Loc.T("Kopírovat"));
    private int hardwareColumnCount = 1;
    // The machine itself (system, processor, memory, board) on the left, its devices on the right.
    private const int HardwareLeftSections = 4;

    private void BuildHardware()
    {
        var top = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 16) };
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hardwareSummary.TextWrapping = TextWrapping.Wrap; hardwareSummary.IsTextSelectionEnabled = true; hardwareSummary.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(hardwareSummary, "hardware-summary");
        top.Children.Add(hardwareSummary);
        hardwareCopy.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(hardwareCopy, "hardware-copy");
        ToolTipService.SetToolTip(hardwareCopy, Loc.T("Zkopírovat celou sestavu jako text do schránky"));
        hardwareCopy.Click += (_, _) => CopyHardware(null);
        Grid.SetColumn(hardwareCopy, 1); top.Children.Add(hardwareCopy);
        hardwareColumns.ColumnDefinitions.Add(new ColumnDefinition()); hardwareColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        for (int i = 0; i < hardwareColumnPanels.Length; ++i) { Grid.SetColumn(hardwareColumnPanels[i], i); hardwareColumns.Children.Add(hardwareColumnPanels[i]); }
        foreach (var (key, title) in HardwareInventory.Sections) {
            var section = new HardwareSectionView(key, title);
            section.CopyButton.Click += (_, _) => CopyHardware(key);
            hardwareSections.Add(key, section);
        }
        AddCpuSensorChoice(hardwareSections["cpu"].Heading);
        AddCpuSensorDetails(hardwareSections["cpu"]);
        // Permissions explain gaps in the data; they stay folded below the inventory.
        var capabilityExpander = new Expander { Header = Loc.T("Oprávnění a dostupnost měření"), Content = capabilities, IsExpanded = false, Margin = new Thickness(0, 24, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(capabilityExpander, "hardware-capabilities");
        var content = new StackPanel(); content.Children.Add(top); content.Children.Add(hardwareColumns); content.Children.Add(capabilityExpander);
        hardwarePage.Content = content; page.Children.Add(hardwarePage);
    }

    private void ResizeHardware()
    {
        // Below 1000 DIP two columns leave the values too little room beside their 150 DIP labels.
        hardwareColumnCount = root.ActualWidth < 1000 ? 1 : 2;
        hardwareColumns.ColumnDefinitions[1].Width = hardwareColumnCount == 1 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        hardwareColumns.ColumnSpacing = hardwareColumnCount == 1 ? 0 : 32;
        ArrangeHardware();
    }

    /// <summary>Places the shown sections in their columns in inventory order, moving only sections that changed place.</summary>
    private void ArrangeHardware()
    {
        var wanted = new List<UIElement>[] { [], [] };
        for (int i = 0; i < HardwareInventory.Sections.Length; ++i) {
            var section = hardwareSections[HardwareInventory.Sections[i].Key];
            if (section.Section is not null) wanted[hardwareColumnCount == 2 && i >= HardwareLeftSections ? 1 : 0].Add(section);
        }
        for (int column = 0; column < hardwareColumnPanels.Length; ++column) {
            var children = hardwareColumnPanels[column].Children;
            for (int i = children.Count - 1; i >= 0; --i) if (!wanted[column].Contains(children[i])) children.RemoveAt(i);
        }
        for (int column = 0; column < hardwareColumnPanels.Length; ++column) HardwareFactRows.Arrange(hardwareColumnPanels[column], wanted[column]);
    }

    private HardwareSources ReadHardwareSources() => new(model.Hardware, SystemFacts.Read(), model.ProcessTime > 0, model.ResourceTime > 0,
        model.CpuModel, model.LogicalProcessors, model.Memory, model.AllResources.ToArray(), model.CpuSensorsEnabled ? model.CpuSensorSummaryFacts() : null);

    private void RefreshHardware()
    {
        capabilities.Refresh(model, servicesModel);
        var sources = ReadHardwareSources();
        var sections = HardwareInventory.Build(sources);
        bool moved = false;
        foreach (var (key, view) in hardwareSections) moved |= view.Update(sections.Find(section => section.Key == key));
        if (moved) ArrangeHardware();
        string summary = HardwareInventory.Summary(sources);
        if (hardwareSummary.Text != summary) hardwareSummary.Text = summary;
        cpuSensorDetails.Visibility = model.CpuSensorsEnabled ? Visibility.Visible : Visibility.Collapsed;
        cpuSensorDetailsRows.Update(model.CpuSensorFacts().Select(pair => new HardwareFact(pair.Key, pair.Value)));
    }

    /// <summary>Copies the shown inventory, or one section of it, as text in the UI language.</summary>
    private void CopyHardware(string? key)
    {
        var shown = HardwareInventory.Sections.Select(section => hardwareSections[section.Key].Section).OfType<HardwareSection>();
        string text = key is null ? HardwareInventory.Text(hardwareSummary.Text, shown) : HardwareInventory.Text("", shown.Where(section => section.Key == key));
        if (!CopyText(text) || key is not null) return;
        hardwareCopy.Content = Loc.T("Zkopírováno");
        DispatcherQueue.TryEnqueue(async () => { await Task.Delay(1500); hardwareCopy.Content = Loc.T("Kopírovat"); });
    }
}
