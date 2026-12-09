using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly ScrollViewer hardwarePage = new() { Visibility = Visibility.Collapsed, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 20, 0) };
    private readonly Grid hardwareCards = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly Dictionary<string, HardwareFactRows> hardwareSections = [];
    private readonly CapabilityPanel capabilities = new();
    private readonly TextBlock hardwareSummary = Label("", 14, 0xe9eef0);
    private readonly Button hardwareCopy = Button(Loc.T("Kopírovat"));
    private Border capabilityCard = null!;

    private void BuildHardware()
    {
        // One line that answers "what machine is this", the facts in compact cards, permissions folded away at the end.
        var top = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 12) };
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hardwareSummary.TextWrapping = TextWrapping.Wrap; hardwareSummary.IsTextSelectionEnabled = true; hardwareSummary.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(hardwareSummary, "hardware-summary");
        top.Children.Add(hardwareSummary);
        hardwareCopy.Height = 30; hardwareCopy.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(hardwareCopy, Loc.T("Zkopírovat celou sestavu jako text do schránky"));
        hardwareCopy.Click += (_, _) => CopyHardware();
        Grid.SetColumn(hardwareCopy, 1); top.Children.Add(hardwareCopy);
        hardwareCards.ColumnDefinitions.Add(new ColumnDefinition()); hardwareCards.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 6; ++i) hardwareCards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var key in new[] { "cpu", "memory", "board", "system", "ups" }) {
            var body = new StackPanel { Padding = new Thickness(14, 12, 14, 12), Spacing = 8 };
            var heading = new Grid();
            heading.ColumnDefinitions.Add(new ColumnDefinition()); heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = Label(key switch { "cpu" => Loc.T("Procesor"), "memory" => Loc.T("Paměť"), "board" => Loc.T("Základní deska a BIOS"),
                "system" => Loc.T("Systém"), _ => Loc.T("Záložní zdroj UPS") }, 14, 0xe9eef0);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.VerticalAlignment = VerticalAlignment.Center; heading.Children.Add(title);
            body.Children.Add(heading);
            if (key == "cpu") AddCpuSensorChoice(heading);
            var values = new HardwareFactRows(); body.Children.Add(values.Panel); hardwareSections.Add(key, values);
            if (key == "cpu") AddCpuSensorDetails(body);
            hardwareCards.Children.Add(Card(body));
        }
        var capabilityExpander = new Expander { Header = Loc.T("Oprávnění a dostupnost měření"), Content = capabilities, IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        capabilityCard = Card(capabilityExpander); hardwareCards.Children.Add(capabilityCard);
        var content = new StackPanel(); content.Children.Add(top); content.Children.Add(hardwareCards);
        hardwarePage.Content = content; page.Children.Add(hardwarePage);
    }

    private void ResizeHardware()
    {
        int columns = root.ActualWidth < 1000 ? 1 : 2;
        hardwareCards.ColumnDefinitions[1].Width = columns == 1 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        var shown = hardwareCards.Children.Take(5).Where(card => card.Visibility == Visibility.Visible).ToArray();
        for (int i = 0; i < shown.Length; ++i) {
            Grid.SetRow((FrameworkElement)shown[i], i / columns);
            Grid.SetColumn((FrameworkElement)shown[i], i % columns);
        }
        Grid.SetRow(capabilityCard, (shown.Length + columns - 1) / columns); Grid.SetColumn(capabilityCard, 0); Grid.SetColumnSpan(capabilityCard, columns);
    }

    private Dictionary<string, Dictionary<string, string>> HardwareFacts()
    {
        var result = new Dictionary<string, Dictionary<string, string>>();
        foreach (var key in hardwareSections.Keys) {
            var facts = model.Hardware.TryGetValue(key, out var available) ? new Dictionary<string, string>(available) : [];
            if (key == "system") facts = SystemFacts.Read();
            if (key == "memory" && model.Memory.State == SampleState.Valid) facts["Instalováno"] = model.Memory.InstalledBytes > 0 ? Display.Number(model.Memory.InstalledBytes / 1073741824d, " GiB") : "Windows nehlásí";
            if (key == "cpu") facts = new Dictionary<string, string> {
                ["Model"] = model.CpuModel.Length > 0 ? model.CpuModel : "Načítání…",
                ["Logické procesory"] = model.LogicalProcessors > 0 ? model.LogicalProcessors.ToString() : "Načítání…"
            }.Concat(facts.Where(fact => fact.Key is not ("Model" or "Logické procesory" or "Rychlost"))).ToDictionary(fact => fact.Key, fact => fact.Value);
            foreach (string name in facts.Keys.ToArray()) facts[name] = HardwareValue(name, facts[name]);
            result[key] = facts;
        }
        return result;
    }

    /// <summary>The firmware and the display driver report their dates as MM/dd/yyyy and the caches in KiB; both are shown the way the rest of the UI writes them.</summary>
    internal static string HardwareValue(string name, string value)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (name is "Datum BIOS" or "Datum ovladače" && DateTime.TryParseExact(value, "MM/dd/yyyy", invariant, System.Globalization.DateTimeStyles.None, out var date))
            return date.ToString("d", Loc.Culture);
        if (name.StartsWith("Mezipaměť L", StringComparison.Ordinal) && value.EndsWith(" KiB", StringComparison.Ordinal)
            && ulong.TryParse(value.AsSpan(0, value.Length - 4), System.Globalization.NumberStyles.None, invariant, out ulong kib) && kib >= 1024)
            return kib % 1024 == 0 ? (kib / 1024).ToString(Loc.Culture) + " MiB" : Display.Bytes(kib * 1024);
        return value;
    }

    private void RefreshHardware()
    {
        capabilities.Refresh(model, servicesModel);
        var all = HardwareFacts();
        foreach (var (key, rows) in hardwareSections) {
            var facts = all[key];
            IEnumerable<KeyValuePair<string, string>> shown = key == "cpu" ? facts.Concat(model.CpuSensorSummaryFacts()) : facts;
            if (key != "cpu" && facts.Count == 0) shown = new Dictionary<string, string> { ["Dostupnost"] = "Údaje zatím nejsou dostupné" };
            rows.Update(shown);
        }
        // A machine without a reported UPS does not need a card saying so.
        var upsCard = hardwareCards.Children[4];
        bool noUps = all["ups"].Count == 0 || all["ups"].Values.Any(value => value.Contains("nehlásí", StringComparison.OrdinalIgnoreCase));
        var upsVisibility = noUps ? Visibility.Collapsed : Visibility.Visible;
        if (upsCard.Visibility != upsVisibility) { upsCard.Visibility = upsVisibility; ResizeHardware(); }
        string Fact(string section, string name) => all[section].TryGetValue(name, out var value) && !value.StartsWith("Načít", StringComparison.Ordinal) && !value.Contains("nehlásí", StringComparison.OrdinalIgnoreCase) && !value.Contains("nedostupn", StringComparison.OrdinalIgnoreCase) ? value : "";
        string bios = Fact("board", "Verze BIOS"), date = Fact("board", "Datum BIOS");
        var parts = new[] {
            Fact("cpu", "Model"),
            string.Join(" ", new[] { Fact("memory", "Instalováno"), Fact("memory", "Typ paměti"), Fact("memory", "Rychlost RAM") }.Where(part => part.Length > 0)),
            Fact("board", "Model desky"),
            bios.Length > 0 ? "BIOS " + bios + (date.Length > 0 ? " (" + date + ")" : "") : "",
            string.Join(" ", new[] { Fact("system", "Windows"), Fact("system", "Verze") }.Where(part => part.Length > 0))
        }.Where(part => part.Length > 0);
        string summary = string.Join("  ·  ", parts);
        if (hardwareSummary.Text != summary) hardwareSummary.Text = summary;
        cpuSensorDetails.Visibility = model.CpuSensorsEnabled ? Visibility.Visible : Visibility.Collapsed;
        cpuSensorDetailsRows.Update(model.CpuSensorFacts());
    }

    private void CopyHardware()
    {
        var text = new System.Text.StringBuilder();
        var titles = new Dictionary<string, string> { ["cpu"] = Loc.T("Procesor"), ["memory"] = Loc.T("Paměť"), ["board"] = Loc.T("Základní deska a BIOS"),
            ["system"] = Loc.T("Systém"), ["ups"] = Loc.T("Záložní zdroj UPS") };
        foreach (var (key, facts) in HardwareFacts()) {
            text.AppendLine(titles[key]);
            foreach (var (name, value) in facts) text.Append("  ").Append(Loc.T(name)).Append(": ").AppendLine(Loc.T(value));
        }
        if (!CopyText(text.ToString())) return;
        hardwareCopy.Content = Loc.T("Zkopírováno");
        DispatcherQueue.TryEnqueue(async () => { await Task.Delay(1500); hardwareCopy.Content = Loc.T("Kopírovat"); });
    }

    private sealed class HardwareFactRows
    {
        private readonly record struct Key(string Name, int Occurrence);
        private sealed record Row(Grid Line, TextBlock Value);
        private readonly Dictionary<Key, Row> rows = [];
        internal StackPanel Panel { get; } = new() { Spacing = 6 };

        internal void Update(IEnumerable<KeyValuePair<string, string>> facts)
        {
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            var seen = new HashSet<Key>();
            var ordered = new List<Row>();
            foreach (var (name, value) in facts) {
                int occurrence = occurrences.GetValueOrDefault(name);
                occurrences[name] = occurrence + 1;
                var key = new Key(name, occurrence); seen.Add(key);
                if (!rows.TryGetValue(key, out var row)) {
                    var line = new Grid { ColumnSpacing = 20 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); line.ColumnDefinitions.Add(new ColumnDefinition());
                    var caption = Label(Loc.T(name), 12, 0x95a4ad); caption.TextWrapping = TextWrapping.Wrap; line.Children.Add(caption);
                    var reading = Label(Loc.T(value), 12, 0xe9eef0); reading.TextWrapping = TextWrapping.Wrap;
                    Grid.SetColumn(reading, 1); line.Children.Add(reading);
                    rows.Add(key, row = new Row(line, reading));
                } else if (row.Value.Text != Loc.T(value)) row.Value.Text = Loc.T(value);
                ordered.Add(row);
            }
            foreach (var key in rows.Keys.Where(key => !seen.Contains(key)).ToArray()) {
                Panel.Children.Remove(rows[key].Line); rows.Remove(key);
            }
            for (int i = 0; i < ordered.Count; ++i) {
                var line = ordered[i].Line;
                if (i < Panel.Children.Count && ReferenceEquals(Panel.Children[i], line)) continue;
                int old = Panel.Children.IndexOf(line);
                if (old >= 0) Panel.Children.RemoveAt(old);
                Panel.Children.Insert(i, line);
            }
        }
    }
}

/// <summary>Windows edition, version and run time for Sestava and the CPU page; the registry values do not change while the system runs.</summary>
internal static class SystemFacts
{
    private static Dictionary<string, string>? fixedFacts;

    /// <summary>Time since Windows started, as days:hours:minutes:seconds like Task Manager.</summary>
    internal static string Uptime() => Uptime(TimeSpan.FromMilliseconds(Environment.TickCount64));

    internal static string Uptime(TimeSpan time) => $"{(int)time.TotalDays}:{time.Hours:00}:{time.Minutes:00}:{time.Seconds:00}";

    /// <summary>ProductName still says Windows 10 on Windows 11; build 22000 is the first Windows 11 release.</summary>
    internal static string ProductName(string product, string build) =>
        int.TryParse(build, out int number) && number >= 22000 && product.StartsWith("Windows 10", StringComparison.Ordinal) ? "Windows 11" + product[10..] : product;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Uptime(new TimeSpan(2, 3, 4, 5)) == "2:03:04:05" && Uptime(TimeSpan.FromMinutes(59)) == "0:00:59:00" && Uptime(TimeSpan.FromDays(100)) == "100:00:00:00",
            "The uptime was not formatted as days:hours:minutes:seconds.");
        Require(ProductName("Windows 10 Pro", "22631") == "Windows 11 Pro" && ProductName("Windows 10 Pro", "19045") == "Windows 10 Pro"
            && ProductName("Windows 10 Pro", "22000") == "Windows 11 Pro" && ProductName("Windows 10 Pro", "21999") == "Windows 10 Pro"
            && ProductName("Windows Server 2022", "22631") == "Windows Server 2022" && ProductName("Windows 10 Pro", "") == "Windows 10 Pro",
            "The Windows 10 product name was not mapped to Windows 11 from build 22000.");
        Require(MainWindow.HardwareValue("Mezipaměť L3", "32768 KiB") == "32 MiB" && MainWindow.HardwareValue("Mezipaměť L1", "512 KiB") == "512 KiB"
            && MainWindow.HardwareValue("Mezipaměť L3", "garbage KiB") == "garbage KiB" && MainWindow.HardwareValue("Model", "32768 KiB") == "32768 KiB",
            "A cache size was not converted to MiB.");
        Require(MainWindow.HardwareValue("Datum BIOS", "03/07/2024") == new DateTime(2024, 3, 7).ToString("d", Loc.Culture)
            && MainWindow.HardwareValue("Datum BIOS", "13/45/2024") == "13/45/2024" && MainWindow.HardwareValue("Verze BIOS", "03/07/2024") == "03/07/2024"
            && MainWindow.HardwareValue("Datum ovladače", "11/28/2026") == new DateTime(2026, 11, 28).ToString("d", Loc.Culture)
            && MainWindow.HardwareValue("Datum ovladače", "nedostupné") == "nedostupné",
            "The BIOS or GPU driver date was not shown in the UI culture.");
    }

    internal static Dictionary<string, string> Read()
    {
        fixedFacts ??= ReadFixed();
        var facts = new Dictionary<string, string>(fixedFacts) {
            ["Spuštěno"] = DateTime.Now.AddMilliseconds(-Environment.TickCount64).ToString("g", Loc.Culture),
            ["Doba provozu"] = Uptime()
        };
        return facts;
    }

    private static Dictionary<string, string> ReadFixed()
    {
        var facts = new Dictionary<string, string>();
        try {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string product = key?.GetValue("ProductName") as string ?? "", build = key?.GetValue("CurrentBuildNumber") as string ?? "";
            product = ProductName(product, build);
            if (product.Length > 0) facts["Windows"] = product;
            if ((key?.GetValue("DisplayVersion") ?? key?.GetValue("ReleaseId")) is string version) facts["Verze"] = version;
            if (build.Length > 0) facts["Sestavení"] = key?.GetValue("UBR") is int revision ? build + "." + revision : build;
            if (key?.GetValue("InstallDate") is int installed && installed > 0)
                facts["Nainstalováno"] = DateTimeOffset.FromUnixTimeSeconds((uint)installed).LocalDateTime.ToString("d", Loc.Culture);
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        facts["Architektura"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        facts["Název počítače"] = Environment.MachineName;
        return facts;
    }
}
