using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    internal void CheckHardwareRefresh()
    {
        bool hadFacts = model.Hardware.TryGetValue("cpu", out var previous);
        bool expanded = cpuSensorDetails.IsExpanded;
        int columns = hardwareColumnCount;
        var cpu = hardwareSections["cpu"];
        var sections = hardwareSections.Values.ToArray();
        var choice = cpuSensorChoice;
        var details = cpuSensorDetails;
        var detailsPanel = cpuSensorDetailsRows.Panel;
        try {
            model.Hardware["cpu"] = new() { ["QA měněný údaj"] = "1", ["QA zachovaný údaj"] = "Stejné" };
            RefreshHardware();
            var panel = cpu.Rows("")!.Panel;
            var changed = HardwareQaLine(panel, "QA měněný údaj");
            var kept = HardwareQaLine(panel, "QA zachovaný údaj");
            var reading = (TextBlock)changed.Children[1];
            var modelLine = HardwareQaLine(panel, "Model");
            cpuSensorDetails.IsExpanded = true;

            model.Hardware["cpu"] = new() { ["QA měněný údaj"] = "2", ["QA zachovaný údaj"] = "Stejné" };
            RefreshHardware();
            HardwareQaRequire(ReferenceEquals(changed, HardwareQaLine(panel, "QA měněný údaj"))
                && ReferenceEquals(reading, changed.Children[1]) && reading.Text == "2" && AutomationProperties.GetName(reading) == "QA měněný údaj: 2"
                && ReferenceEquals(kept, HardwareQaLine(panel, "QA zachovaný údaj")), "A changed hardware value replaced existing rows or kept its old accessible name.");

            model.Hardware["cpu"] = new() { ["QA nový údaj"] = "Nové", ["QA měněný údaj"] = "2", ["QA zachovaný údaj"] = "Stejné" };
            RefreshHardware();
            var added = HardwareQaLine(panel, "QA nový údaj");
            HardwareQaRequire(ReferenceEquals(changed, HardwareQaLine(panel, "QA měněný údaj"))
                && ReferenceEquals(kept, HardwareQaLine(panel, "QA zachovaný údaj")), "Adding a hardware fact replaced neighboring rows.");

            model.Hardware["cpu"] = new() { ["QA zachovaný údaj"] = "Stejné", ["QA nový údaj"] = "Nové" };
            RefreshHardware();
            HardwareQaRequire(!panel.Children.Contains(changed)
                && ReferenceEquals(kept, HardwareQaLine(panel, "QA zachovaný údaj"))
                && ReferenceEquals(added, HardwareQaLine(panel, "QA nový údaj"))
                && panel.Children.IndexOf(kept) < panel.Children.IndexOf(added), "Removing or reordering facts rebuilt unrelated hardware rows.");
            var unchanged = panel.Children.ToArray();
            RefreshHardware();
            HardwareQaRequire(unchanged.SequenceEqual(panel.Children) && ReferenceEquals(modelLine, HardwareQaLine(panel, "Model")),
                "Repeated hardware refresh replaced stable facts.");
            HardwareQaRequire(sections.SequenceEqual(hardwareSections.Values) && ReferenceEquals(panel, cpu.Rows("")!.Panel)
                && ReferenceEquals(choice, cpuSensorChoice) && ReferenceEquals(details, cpuSensorDetails)
                && ReferenceEquals(detailsPanel, cpuSensorDetailsRows.Panel) && cpuSensorDetails.IsExpanded,
                "Hardware refresh recreated sections, sensor controls or the expanded details panel.");
            var shownFacts = cpu.Section!.Devices[0].Facts;
            HardwareQaRequire(panel.Children.OfType<Grid>().Select(line => (((TextBlock)line.Children[0]).Text, ((TextBlock)line.Children[1]).Text))
                .SequenceEqual(shownFacts.Select(fact => (fact.Label, fact.Value))), "The shown CPU rows differ from the inventory model that is copied.");

            foreach (var (key, title) in HardwareInventory.Sections) {
                var section = hardwareSections[key];
                HardwareQaRequire(AutomationProperties.GetAutomationId(section) == "hardware-section-" + key && AutomationProperties.GetName(section) == title
                    && AutomationProperties.GetAutomationId(section.CopyButton) == "hardware-copy-" + key
                    && AutomationProperties.GetName(section.CopyButton).Length > 0, "A hardware section lost its automation id or name: " + key);
            }
            var shown = HardwareInventory.Sections.Select((section, index) => (View: hardwareSections[section.Key], Index: index))
                .Where(item => item.View.Section is not null).ToArray();
            hardwareColumnCount = 2; ArrangeHardware();
            HardwareQaRequire(hardwareColumnPanels[0].Children.SequenceEqual(shown.Where(item => item.Index < HardwareLeftSections).Select(item => item.View))
                && hardwareColumnPanels[1].Children.SequenceEqual(shown.Where(item => item.Index >= HardwareLeftSections).Select(item => item.View)),
                "Two hardware columns did not keep the machine on the left and its devices on the right.");
            hardwareColumnCount = 1; ArrangeHardware();
            HardwareQaRequire(hardwareColumnPanels[0].Children.SequenceEqual(shown.Select(item => item.View)) && hardwareColumnPanels[1].Children.Count == 0
                && sections.SequenceEqual(hardwareSections.Values), "One hardware column lost the section order or recreated sections.");

            var qa = new HardwareSectionView("qa", "QA");
            static HardwareDevice Device(string id, string value) => new(id, "Zařízení " + id, [new("Hodnota", value)]);
            HardwareQaRequire(qa.Update(new("qa", "QA", [Device("a", "1"), Device("b", "2")])), "A new section did not report that it appeared.");
            var first = qa.DeviceElement("a"); var second = qa.DeviceElement("b"); var firstLine = qa.Rows("a")!.Panel.Children[0];
            var devicesPanel = (Panel)qa.Children[1];
            HardwareQaRequire(!qa.Update(new("qa", "QA", [Device("b", "2"), Device("a", "3")]))
                && devicesPanel.Children.SequenceEqual(new[] { second!, first! }) && ReferenceEquals(firstLine, qa.Rows("a")!.Panel.Children[0])
                && ((TextBlock)((Grid)firstLine).Children[1]).Text == "3", "Reordered or changed devices were rebuilt.");
            qa.Update(new("qa", "QA", [Device("a", "3")]));
            HardwareQaRequire(qa.DeviceElement("b") is null && devicesPanel.Children.SequenceEqual(new[] { first! }) && qa.RowCount == 1,
                "A removed device kept its rows.");
            HardwareQaRequire(qa.Update(null) && qa.Section is null && !qa.Update(null), "Hiding a section did not report the change once.");

            var repeated = new HardwareFactRows();
            repeated.Update([new("Stejný název", "První"), new("Stejný název", "Druhý")]);
            var one = repeated.Panel.Children[0]; var two = repeated.Panel.Children[1];
            repeated.Update([new("Stejný název", "Změněné"), new("Stejný název", "Druhý")]);
            HardwareQaRequire(ReferenceEquals(one, repeated.Panel.Children[0]) && ReferenceEquals(two, repeated.Panel.Children[1])
                && ((TextBlock)((Grid)one).Children[1]).Text == "Změněné"
                && ((TextBlock)((Grid)two).Children[1]).Text == "Druhý", "Equal hardware labels lost their distinct occurrences.");
        } finally {
            if (hadFacts) model.Hardware["cpu"] = previous!;
            else model.Hardware.Remove("cpu");
            cpuSensorDetails.IsExpanded = expanded;
            hardwareColumnCount = columns; ArrangeHardware();
            RefreshHardware();
        }
        App.Trace("Hardware refresh passed: stableRows=True; changedText=True; addRemoveReorder=True; stableSensorControls=True; devices=True; columns=True; automationIds=True; duplicateLabels=True");
    }

    private static Grid HardwareQaLine(StackPanel panel, string caption) => panel.Children.OfType<Grid>()
        .Single(line => line.Children[0] is TextBlock text && text.Text == Loc.T(caption));

    private static void HardwareQaRequire(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
