using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Limits of the readings in the main window: the judging once a second, the notifications, the limits dialog and the quick overview.</summary>
public sealed partial class MainWindow
{
    private const string SessionThresholds = "thresholds";
    private static readonly string[] ThresholdIds = ["cpu", "memory", "disk", "gpu", "gpu-temperature"];
    private ThresholdConfig thresholds = ThresholdConfig.Defaults();
    private readonly ThresholdTracker thresholdTracker = new();
    private readonly ThresholdAlertLimiter thresholdLimiter = new();
    private readonly double?[] thresholdValues = new double?[ThresholdConfig.Count];
    private QuickPanelWindow? quickPanel;

    /// <summary>Adds the settings row of the limits and the rows of the desktop monitor, and closes the quick overview with the window.</summary>
    private void RegisterThresholdSettings()
    {
        settings.Add(new ButtonSetting("thresholds", SettingSection.Devices, Loc.T("Prahy zatížení"),
            Loc.T("Vysoké a kritické hodnoty zbarví ikonu u hodin a mohou poslat oznámení."), Loc.T("Nastavit prahy…"), () => _ = EditThresholdsAsync()) {
            AutomationId = "setting-thresholds",
            Tip = Loc.T("Procesor, paměť, disk, GPU a teplota GPU. Stav se změní, až hodnota zůstane nad prahem po dobu prodlevy, a vrátí se o 3 body (3 °C) pod práh.")
        });
        RegisterMonitorSettings();
        Closed += (_, _) => quickPanel?.Close();
    }

    private void RestoreThresholds(Dictionary<string, string> saved)
    {
        thresholds = ThresholdConfig.Parse(saved.GetValueOrDefault(SessionThresholds));
        // The notifications need the icon; when it cannot be added they stay off rather than silently doing nothing.
        if (thresholds.Notify && !SyncTrayIcon()) thresholds.Notify = false;
    }

    /// <summary>Reads the five readings from the samples the application has; a stale, unavailable or missing sample leaves its reading empty.</summary>
    private void CollectThresholdValues()
    {
        Array.Clear(thresholdValues);
        void Highest(ThresholdReading reading, double value)
        {
            ref var slot = ref thresholdValues[(int)reading];
            if (slot is not { } current || value > current) slot = value;
        }
        foreach (var row in model.AllResources) {
            if (row.Stale) continue;
            bool valid = row.Primary.State == SampleState.Valid;
            switch (row.Kind) {
                case ResourceKind.Cpu when valid: Highest(ThresholdReading.Cpu, row.Primary.Value); break;
                case ResourceKind.Memory when valid && row.Capacity > 0: Highest(ThresholdReading.Memory, row.Primary.Value / row.Capacity * 100); break;
                case ResourceKind.Disk when valid: Highest(ThresholdReading.Disk, row.Primary.Value); break;
                case ResourceKind.Gpu:
                    if (valid) Highest(ThresholdReading.Gpu, row.Primary.Value);
                    if (row.Gpu is { Temperature.State: SampleState.Valid } gpu) Highest(ThresholdReading.GpuTemperature, gpu.Temperature.Value);
                    break;
            }
        }
    }

    /// <summary>
    /// Judges the readings; it runs once a second while the icon exists and nothing else needs the result. Returns the worst reading
    /// with its level and value, or null while every reading is normal.
    /// </summary>
    private (ThresholdReading Reading, AlertLevel Level, double Value)? FollowThresholds()
    {
        CollectThresholdValues();
        long now = Environment.TickCount64;
        thresholdTracker.Update(thresholdValues, now, thresholds);
        if (thresholds.Notify)
            for (int i = 0; i < ThresholdConfig.Count; ++i) {
                var reading = (ThresholdReading)i;
                if (thresholdTracker.Raised(reading) && thresholdValues[i] is { } value) NotifyThreshold(reading, thresholdTracker.Level(reading), value, now);
            }
        return thresholdTracker.Worst is { } worst && thresholdValues[(int)worst] is { } shown ? (worst, thresholdTracker.WorstLevel, shown) : null;
    }

    private void NotifyThreshold(ThresholdReading reading, AlertLevel level, double value, long now)
    {
        if (!TrayIcon.CanNotify || !thresholdLimiter.Allow(reading, now)) return;
        TrayIcon.Notify(ThresholdText.Title(reading, level), ThresholdText.Body(ThresholdText.Value(reading, value), ThresholdConsumers(reading)), level == AlertLevel.Critical);
    }

    /// <summary>The three biggest consumers of a reading from the process samples. The GPU has them only while the GPU counters are being read.</summary>
    private List<(string Name, string Value)> ThresholdConsumers(ThresholdReading reading)
    {
        var result = new List<(string Name, string Value)>(3);
        switch (reading) {
            case ThresholdReading.Cpu: foreach (var row in model.TopConsumers(false)) result.Add((row.Name, row.CpuText)); break;
            case ThresholdReading.Memory: foreach (var row in model.TopConsumers(true)) result.Add((row.Name, row.WorkingText)); break;
            case ThresholdReading.Disk:
                foreach (var row in model.TopDiskConsumers()) result.Add((row.Name, Display.MegabytesPerSecond(row.ReadIo.Value + row.WriteIo.Value)));
                break;
            default:
                foreach (var row in model.Processes.Where(process => process.Key.Pid != 0 && !process.Ended && !process.Stale && process.Gpu.State == SampleState.Valid && process.Gpu.Value > 0)
                    .OrderByDescending(process => process.Gpu.Value).Take(3)) result.Add((row.Name, row.GpuText));
                break;
        }
        return result;
    }

    private void ApplyThresholds(ThresholdConfig config)
    {
        thresholds = config; thresholdTracker.Reset();
        if (!SyncTrayIcon() && thresholds.Notify) { thresholds.Notify = false; Note(Loc.T("Ikonu v oznamovací oblasti se nepodařilo přidat.")); }
        else if (!TrayIcon.Shown && thresholds.Limits.Any(limit => limit.Enabled)) Note(Loc.T("Bez ikony u hodin prahy barví jen údaj ve Výkonu."));
        SaveSession();
        UpdateTrayTip();
    }

    /// <summary>Opens the quick overview beside the icon, at the rectangle the shell gives for it or at the mouse.</summary>
    private void OpenQuickPanel()
    {
        if (quickPanel is not null || !TrayIcon.Shown) return;
        var anchor = TrayIcon.TryGetIconRect(out var rect) ? rect : TrayIcon.CursorAnchor();
        var panel = new QuickPanelWindow {
            OpenDevice = row => { RestoreFromTray(); SelectResource(row); ShowView(DesktopView.Performance); },
            OpenProcess = row => { RestoreFromTray(); if (model.IsCurrent(row)) RevealProcess(row); }
        };
        quickPanel = panel;
        panel.Closed += (_, _) => { if (ReferenceEquals(quickPanel, panel)) quickPanel = null; };
        panel.Refresh(model, thresholdTracker);
        panel.ShowAt(anchor);
    }

    /// <summary>Opens the overview for real beside a made-up icon in a corner of the work area, reads its place and closes it.</summary>
    private void CheckQuickPanel()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var panel = new QuickPanelWindow();
        try {
            panel.Refresh(model, thresholdTracker);
            panel.ShowAt(new(area.X + area.Width - 24, area.Y + area.Height, 24, 24));
            var at = panel.AppWindow.Position; var size = panel.AppWindow.Size;
            if (size.Width < 100 || size.Height < 100 || at.X < area.X || at.Y < area.Y || at.X + size.Width > area.X + area.Width || at.Y + size.Height > area.Y + area.Height)
                throw new InvalidOperationException($"The quick overview opened at {at.X},{at.Y} {size.Width}x{size.Height}, outside the work area.");
            App.Trace($"Quick overview passed: {size.Width}x{size.Height} at {at.X},{at.Y}");
        } finally { panel.Close(); }
    }

    /// <summary>The dialog of the limits: a row for each reading, the delay and the notification switch. Saving is possible only while everything is valid.</summary>
    private async Task EditThresholdsAsync()
    {
        // Only one ContentDialog can be open.
        if (shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy) return;
        shortcutsOpen = true;
        try {
            var current = thresholds;
            ThresholdConfig? latest = current;
            int count = ThresholdConfig.Count;
            var checks = new CheckBox[count]; var highs = new TextBox[count]; var criticals = new TextBox[count];
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int i = 0; i <= count; ++i) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var highHeader = Label(Loc.T("Vysoký práh"), 11, 0x95a4ad); var criticalHeader = Label(Loc.T("Kritický práh"), 11, 0x95a4ad);
            Grid.SetColumn(highHeader, 1); Grid.SetColumn(criticalHeader, 2);
            grid.Children.Add(highHeader); grid.Children.Add(criticalHeader);
            var error = Label("", 12, 0xe8a0a0); error.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(error, "threshold-error");
            var notify = new CheckBox { Content = Loc.T("Upozornit oznámením Windows"), IsChecked = current.Notify, MinHeight = 0 };
            AutomationProperties.SetAutomationId(notify, "threshold-notify");
            ToolTipService.SetToolTip(notify, Loc.T("Nejvýše jedno oznámení na údaj za čtvrt hodiny, s názvem údaje a třemi největšími spotřebiteli. Potřebuje ikonu v oznamovací oblasti, ta se zapne."));
            var delay = new TextBox { Text = current.DelaySeconds.ToString(CultureInfo.InvariantCulture), Width = 72, Height = 30, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font, MaxLength = 3 };
            AutomationProperties.SetAutomationId(delay, "threshold-delay");
            AutomationProperties.SetName(delay, Loc.T("Prodleva před změnou stavu v sekundách"));
            ToolTipService.SetToolTip(delay, Loc.T("Stav se změní, až hodnota zůstane nad prahem tuto dobu, a vrátí se o 3 body (3 °C) pod práh."));
            ContentDialog? dialog = null;
            void Validate()
            {
                var rows = new ThresholdInputRow[count];
                for (int i = 0; i < count; ++i) rows[i] = new(checks[i].IsChecked == true, highs[i].Text, criticals[i].Text);
                var result = ThresholdConfig.FromInput(current, rows, delay.Text, notify.IsChecked == true);
                latest = result.Config;
                string message = result.Config is null ? ThresholdConfig.ProblemText(result.Problem, result.Row) : "";
                if (error.Text != message) error.Text = message;
                if (dialog is not null) dialog.IsPrimaryButtonEnabled = result.Config is not null;
            }
            for (int i = 0; i < count; ++i) {
                int row = i + 1; var reading = (ThresholdReading)i; var limit = current.Limits[i]; string name = ThresholdText.Name(reading), id = ThresholdIds[i];
                string unit = reading == ThresholdReading.GpuTemperature ? "°C" : "%";
                var check = new CheckBox { Content = name, IsChecked = limit.Enabled, MinHeight = 0, MinWidth = 0 };
                var high = Threshold(limit.High, Loc.F("{0}: vysoký práh", name), "threshold-" + id + "-high", limit.Enabled);
                var critical = Threshold(limit.Critical, Loc.F("{0}: kritický práh", name), "threshold-" + id + "-critical", limit.Enabled);
                AutomationProperties.SetAutomationId(check, "threshold-" + id);
                // Not Click: a screen reader toggles a check box without one.
                void Switched(object sender, RoutedEventArgs args) { high.IsEnabled = critical.IsEnabled = check.IsChecked == true; Validate(); }
                check.Checked += Switched; check.Unchecked += Switched;
                high.TextChanged += (_, _) => Validate(); critical.TextChanged += (_, _) => Validate();
                checks[i] = check; highs[i] = high; criticals[i] = critical;
                var unitText = Label(unit, 12, 0x95a4ad); unitText.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(check, row); Grid.SetRow(high, row); Grid.SetColumn(high, 1); Grid.SetRow(critical, row); Grid.SetColumn(critical, 2); Grid.SetRow(unitText, row); Grid.SetColumn(unitText, 3);
                grid.Children.Add(check); grid.Children.Add(high); grid.Children.Add(critical); grid.Children.Add(unitText);
            }
            notify.Checked += (_, _) => Validate(); notify.Unchecked += (_, _) => Validate(); delay.TextChanged += (_, _) => Validate();
            var delayLabel = Label(Loc.T("Prodleva (s)"), 12, 0xe9eef0); delayLabel.VerticalAlignment = VerticalAlignment.Center;
            var delayLine = new Grid { ColumnSpacing = 10 };
            delayLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); delayLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            Grid.SetColumn(delay, 1); delayLine.Children.Add(delayLabel); delayLine.Children.Add(delay);
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(grid); content.Children.Add(delayLine); content.Children.Add(notify); content.Children.Add(error);
            AutomationProperties.SetAutomationId(content, "threshold-dialog");
            dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Prahy zatížení"), XamlRoot = root.XamlRoot, Content = content,
                PrimaryButtonText = Loc.T("Uložit"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary
            });
            Validate();
            ContentDialogResult choice;
            try { choice = await dialog.ShowAsync(); }
            catch (System.Runtime.InteropServices.COMException) { return; }
            if (choice == ContentDialogResult.Primary && latest is { } config) ApplyThresholds(config);
        } finally { shortcutsOpen = false; }
    }

    private static TextBox Threshold(int value, string name, string id, bool enabled)
    {
        var box = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Width = 72, Height = 30, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font, MaxLength = 3, IsEnabled = enabled };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, name);
        return box;
    }
}
