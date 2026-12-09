using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private void RefreshProcessOverview()
    {
        var cpu = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Cpu);
        UpdateProcessOverview(ResourceKind.Cpu, "CPU", cpu?.Value ?? Loc.T("Načítám…"), cpu, Loc.T("Celkové využití procesoru; otevřít graf procesoru."));

        var memory = model.Resources.FirstOrDefault(row => row.Kind == ResourceKind.Memory);
        UpdateProcessOverview(ResourceKind.Memory, "RAM", memory?.Summary ?? Loc.T("Načítám…"), memory, Loc.T("Použitá a celková fyzická paměť; otevřít graf paměti."));

        var disks = model.Resources.Where(row => row.Kind == ResourceKind.Disk).ToArray();
        var disk = disks.Where(row => !row.Stale && row.Primary.State == SampleState.Valid)
            .OrderByDescending(row => row.Primary.Value).FirstOrDefault();
        UpdateProcessOverview(ResourceKind.Disk, Loc.T("Disky · maximum"), disk?.Value ?? Loc.F("{0} zařízení", disks.Length), disk,
            disk is null ? Loc.T("Aktivita disků právě není dostupná.") : Loc.F("Nejvyšší aktuální aktivita: {0} · {1}", disk.Title, disk.Description));

        var network = model.Resources.Where(row => row.Kind == ResourceKind.Network && ResourceRow.IsNativeStatus(row.Status, "Připojeno"))
            .OrderByDescending(row => Rate(row.Primary) + Rate(row.Secondary)).FirstOrDefault();
        UpdateProcessOverview(ResourceKind.Network, Loc.T("Síť"), network?.Value ?? Loc.T("Žádné připojení"), network,
            network is null ? Loc.T("Žádný připojený adaptér v tomto pohledu.")
                : Loc.F("Největší aktuální provoz: {0}. Příjem a odesílání tohoto adaptéru; hodnoty adaptérů se nesčítají.", network.Title));

        // The column headings repeat the Performance view's resources; nothing is collected for them.
        static bool Valid(ResourceRow? row) => row is { Stale: false, Primary.State: SampleState.Valid };
        static string Percent(double value) => Display.Number(value, " %", 0);
        processTable.SetTotal(2, Valid(cpu) ? Percent(cpu!.Primary.Value) : "—");
        string used = Valid(memory) && memory!.Capacity > 0 ? Percent(memory.Primary.Value / memory.Capacity * 100) : "—";
        processTable.SetTotal(11, used); processTable.SetTotal(3, used); processTable.SetTotal(4, used);
        double read = 0, write = 0; bool measured = false;
        foreach (var row in disks) {
            if (row.Stale || row.Secondary.State != SampleState.Valid || row.Tertiary.State != SampleState.Valid) continue;
            measured = true; read += Rate(row.Secondary); write += Rate(row.Tertiary);
        }
        processTable.SetTotal(5, measured ? Display.Number(read / 1048576, " MiB/s") : "—");
        processTable.SetTotal(6, measured ? Display.Number(write / 1048576, " MiB/s") : "—");
        processTable.SetTotal(7, network is { Stale: false } ? Display.Number((Rate(network.Primary) + Rate(network.Secondary)) / 1_000_000, " Mb/s") : "—");
        var gpu = model.Resources.Where(row => row.Kind == ResourceKind.Gpu && Valid(row)).MaxBy(row => row.Primary.Value);
        processTable.SetTotal(10, gpu is null ? "—" : Percent(gpu.Primary.Value));
    }

    private static double Rate(Metric metric) => metric.State == SampleState.Valid && double.IsFinite(metric.Value) ? metric.Value : 0;

    private void UpdateProcessOverview(ResourceKind kind, string caption, string text, ResourceRow? target, string description)
    {
        if (!overviewValues.TryGetValue(kind, out var value)) {
            var button = Button("");
            button.Height = 28; button.Padding = new Thickness(6, 0, 6, 0); button.BorderThickness = new Thickness(0);
            button.Background = Display.Brush(0x171d21);
            var label = Label(caption, 11, 0x95a4ad);
            var metric = Label(text, 12, Display.ResourceColor(kind));
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(label); content.Children.Add(metric); button.Content = content;
            button.Click += (_, _) => {
                if (button.DataContext is not ResourceRow row || !model.Resources.Contains(row)) return;
                resourceList.SelectedItem = row; ShowView(DesktopView.Performance);
            };
            AutomationProperties.SetAutomationId(button, "process-overview-" + kind.ToString().ToLowerInvariant());
            value = (button, label, metric); overviewValues.Add(kind, value); overview.Children.Add(button);
        }
        if (value.Caption.Text != caption) value.Caption.Text = caption;
        if (value.Value.Text != text) value.Value.Text = text;
        if (!ReferenceEquals(value.Action.DataContext, target)) value.Action.DataContext = target;
        SetEnabled(value.Action, target is not null); SetToolTip(value.Action, description);
        string name = caption + ": " + text;
        if (AutomationProperties.GetName(value.Action) != name) AutomationProperties.SetName(value.Action, name);
    }

    // Property writes with an unchanged value still invalidate layout and notify automation, so refresh paths write only on change.
    private static void SetEnabled(Control control, bool value) { if (control.IsEnabled != value) control.IsEnabled = value; }
    private static void SetToolTip(DependencyObject target, string? tip) { if (!Equals(ToolTipService.GetToolTip(target), tip)) ToolTipService.SetToolTip(target, tip); }
}
