using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace NksTaskMgr.WinUI;

/// <summary>What a settings file holds, by section; every value is still text that a reader of the real file has to accept.</summary>
/// <param name="Settings">Choices of the settings page by row key: 1 or 0 for a switch, the id of the option for a list.</param>
/// <param name="Layout">Table layouts by session key.</param>
/// <param name="RuleLines">Lines of the rules file.</param>
/// <param name="MuteLines">Lines of the list of programs that are not reported.</param>
/// <param name="Skipped">Lines that this version could not place: unknown sections, lines without a value, entries past the limits.</param>
internal sealed record SettingsDocument(SortedDictionary<string, string> Settings, SortedDictionary<string, string> Layout, List<string> RuleLines,
    List<string> MuteLines, int Skipped = 0)
{
    /// <summary>True when the file has a section of the rules or of the muted programs, empty or not; a file without it leaves them as they are.</summary>
    internal bool RulesPresent { get; init; }
    internal bool MutesPresent { get; init; }
}

/// <summary>
/// The settings file: a text of sections, readable and editable. The choices of the settings page, the table layouts, the process rules and the
/// programs that are not reported go in; history, notes, the window position and the state of the views stay out, and so does every path of this
/// computer except those in the rules.
/// </summary>
internal static class SettingsTransfer
{
    internal const string Header = "# NKS Task Manager settings";
    internal const int Version = 1;
    /// <summary>More than 64 rules, 500 muted programs and the choices can produce; a larger file is not one this application wrote.</summary>
    internal const long MaximumBytes = 1024 * 1024;
    internal const int MaximumSettings = 200, MaximumLayout = 40;

    /// <summary>The table layouts a file may carry, with the words the preview uses for them.</summary>
    internal static readonly (string Key, string Title)[] LayoutKeys = [
        ("columns", Loc.T("Sloupce tabulky procesů")), ("heat", Loc.T("Barevné zvýraznění v tabulce procesů")),
        ("values", Loc.T("Hodnoty v procentech v tabulce procesů")), ("startup", Loc.T("Sloupce stránky Po spuštění")),
        ("thresholds", Loc.T("Prahy zatížení")), ("devices-hidden", Loc.T("Skrytá zařízení ve Výkonu")), ("devices-order", Loc.T("Pořadí zařízení ve Výkonu"))];

    internal static string Write(SettingsDocument document)
    {
        var text = new StringBuilder(Header).Append('\n').Append("version=").Append(Version).Append('\n');
        text.Append("[settings]\n");
        foreach (var (key, value) in document.Settings) text.Append(key).Append('=').Append(value).Append('\n');
        text.Append("[layout]\n");
        foreach (var (key, value) in document.Layout) text.Append(key).Append('=').Append(value).Append('\n');
        text.Append("[rules]\n");
        foreach (string line in document.RuleLines) text.Append(line).Append('\n');
        text.Append("[muted]\n");
        foreach (string line in document.MuteLines) text.Append(line).Append('\n');
        return text.ToString();
    }

    /// <summary>Reads a settings file; the problem is set, in words for the user, when the file is not one this version can read at all.</summary>
    internal static (SettingsDocument? Document, string? Problem) Parse(string text)
    {
        var lines = text.Split('\n');
        int index = 0;
        string Next() => lines[index++].TrimEnd('\r');
        if (lines.Length < 2 || Next() != Header) return (null, Loc.T("Soubor není soubor nastavení NKS Task Manageru."));
        // Comment lines and empty lines before the first section are skipped; a version line has to come before it.
        int version = 0;
        while (index < lines.Length && !lines[index].StartsWith('[')) {
            string line = Next();
            if (line.StartsWith("version=", StringComparison.Ordinal)) {
                if (!int.TryParse(line.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out version)) return (null, Loc.T("Číslo verze v souboru nastavení je poškozené."));
            }
        }
        if (version == 0) return (null, Loc.T("Soubor nastavení nemá číslo verze."));
        if (version > Version) return (null, Loc.T("Soubor nastavení je z novější verze, tato verze mu nerozumí."));
        var document = new SettingsDocument([], [], [], []);
        int skipped = 0; string section = ""; bool rulesPresent = false, mutesPresent = false;
        while (index < lines.Length) {
            string line = Next();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { section = line; rulesPresent |= section == "[rules]"; mutesPresent |= section == "[muted]"; continue; }
            switch (section) {
                case "[settings]" or "[layout]": {
                    int split = line.IndexOf('=');
                    var target = section == "[settings]" ? document.Settings : document.Layout;
                    if (split <= 0 || !SettingsRegistry.ValidKey(line[..split]) || target.Count >= (section == "[settings]" ? MaximumSettings : MaximumLayout)) ++skipped;
                    else target[line[..split]] = line[(split + 1)..];
                    break;
                }
                case "[rules]": if (document.RuleLines.Count < 4 * ProcessRules.MaximumRules) document.RuleLines.Add(line); else ++skipped; break;
                case "[muted]": if (document.MuteLines.Count < 2 * LeakMuteTable.MaxEntries) document.MuteLines.Add(line); else ++skipped; break;
                default: ++skipped; break;
            }
        }
        return (document with { Skipped = skipped, RulesPresent = rulesPresent, MutesPresent = mutesPresent }, null);
    }

    /// <summary>True when the value is one the layout of that key accepts, judged by the reader the application itself uses at start.</summary>
    internal static bool LayoutValid(string key, string value) => key switch {
        "columns" => new ProcessColumns().Restore(value),
        "heat" => value is "0" or "1",
        "values" => SessionState.Numbers(value) is [0 or 1, 0 or 1, 0 or 1],
        "startup" => MainWindow.StartupColumnsText(MainWindow.StartupColumnsFrom(value)) == value && !value.Contains(' '),
        "thresholds" => ThresholdConfig.Parse(value).Serialize() == value,
        "devices-hidden" => value.Length == 0 || DeviceLayout.Parse(value, DeviceLayout.MaxHiddenText) is not null,
        "devices-order" => value.Length == 0 || DeviceLayout.Parse(value, DeviceLayout.MaxOrderText) is not null,
        _ => false
    };

    /// <summary>True for a switch value and for the id of one of the options.</summary>
    internal static bool SettingValid(SettingRow row, string value) => row switch {
        ToggleSetting => value is "0" or "1",
        ChoiceSetting choice => choice.Options.Any(option => option.Id == value),
        _ => false
    };

    /// <summary>The rows of the settings page that a file carries: switches and lists, without the rights and the start after sign-in, which belong to the computer.</summary>
    internal static bool Transferable(SettingRow row) => row is ToggleSetting or ChoiceSetting && row.Section.Key != SettingSection.Rights.Key && row.Key != "autostart"
        && row.Available?.Invoke() != false;

    internal static string SettingText(SettingRow row, string value) => row switch {
        ToggleSetting => value == "1" ? Loc.T("zapnuto") : Loc.T("vypnuto"),
        ChoiceSetting choice => choice.Options.FirstOrDefault(option => option.Id == value)?.Label ?? value,
        _ => value
    };

    /// <summary>Keys of the file whose value differs from the current one; a key the current state does not have counts as different.</summary>
    internal static List<string> Changed(IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> imported)
        => imported.Where(pair => !current.TryGetValue(pair.Key, out var now) || now != pair.Value).Select(pair => pair.Key).ToList();

    /// <summary>The name of the copy of the present state that is kept before an import.</summary>
    internal static string BackupName(DateTime utc) => "settings-" + utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + ".txt";

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var rule = ProcessRules.Line(new ProcessRule(0, true, "invented.exe", @"Q:\Invented\invented.exe", "Invented Publisher", 0x40, RuleEfficiency.On, 0, []));
        var document = new SettingsDocument(new() { ["theme"] = "dark", ["tray"] = "1" }, new() { ["heat"] = "0", ["startup"] = "5,9" }, [rule], ["path\tQ:\\Invented\\one.exe", "name\ttwo.exe"]);
        var (read, problem) = Parse(Write(document));
        Require(problem is null && read is not null && read.Settings.SequenceEqual(document.Settings) && read.Layout.SequenceEqual(document.Layout) && read.RuleLines.SequenceEqual(document.RuleLines)
            && read.MuteLines.SequenceEqual(document.MuteLines) && read.Skipped == 0, "A settings file did not survive its text.");
        Require(ProcessRules.ParseLine(read!.RuleLines[0]) is { Name: "invented.exe", Priority: 0x40, Efficiency: RuleEfficiency.On }, "A rule line of the file was not read by the reader of the rules.");
        Require(Parse(Write(document).Replace("\n", "\r\n")).Document?.Settings.Count == 2, "A file with Windows line breaks was not read.");
        Require(Parse("").Problem is not null && Parse("# Another file\nversion=1\n").Problem is not null && Parse(Header + "\n[settings]\ntheme=dark\n").Problem is not null
            && Parse(Header + "\nversion=2\n").Problem is not null && Parse(Header + "\nversion=x\n").Problem is not null, "A file that is not a readable settings file was accepted.");
        Require(read.RulesPresent && read.MutesPresent && Parse(Header + "\nversion=1\n[settings]\ntheme=dark\n").Document is { RulesPresent: false, MutesPresent: false },
            "A file without the sections of the rules and the muted programs was read as having them.");
        var odd = Parse(Header + "\n# comment\nversion=1\n[settings]\nBad Key=1\nnovalue\ntheme=dark\n[unknown]\nx=1\n[muted]\nname\ta.exe\n").Document;
        Require(odd is not null && odd.Settings.Count == 1 && odd.Skipped == 3 && odd.MuteLines.Count == 1, "Unknown sections or damaged lines were not counted and skipped.");
        Require(Parse(Header + "\nversion=1\n[settings]\n" + string.Concat(Enumerable.Range(0, MaximumSettings + 5).Select(index => "key-" + index.ToString(CultureInfo.InvariantCulture) + "=1\n"))).Document is { Skipped: 5 },
            "More settings than the limit were read.");
        Require(LayoutValid("heat", "1") && !LayoutValid("heat", "2") && LayoutValid("values", "1,0,1") && !LayoutValid("values", "1,0") && !LayoutValid("values", "1,0,2")
            && LayoutValid("startup", "5,9") && !LayoutValid("startup", "5,x") && !LayoutValid("startup", "9,5") && !LayoutValid("unknown", "1") && !LayoutValid("columns", "garbage")
            && LayoutValid("columns", new ProcessColumns().Serialize()) && LayoutValid("startup", ""), "A table layout was not judged as its reader judges it.");
        var toggle = new ToggleSetting("invented-toggle", SettingSection.Window, "T", "S", () => false, _ => { });
        var choice = new ChoiceSetting("invented-choice", SettingSection.Window, "C", "S", [new("a", "Alpha"), new("b", "Beta")], () => "a", _ => { }, "a");
        var rights = new ToggleSetting("invented-rights", SettingSection.Rights, "R", "S", () => false, _ => { });
        Require(SettingValid(toggle, "1") && SettingValid(toggle, "0") && !SettingValid(toggle, "on") && SettingValid(choice, "b") && !SettingValid(choice, "c") && !SettingValid(choice, "")
            && !SettingValid(new ButtonSetting("invented-button", SettingSection.Window, "B", "S", "Go", () => { }), "1"), "A setting value was not judged by its row.");
        Require(Transferable(toggle) && Transferable(choice) && !Transferable(rights) && !Transferable(toggle with { Key = "autostart" })
            && !Transferable(toggle with { Available = () => false }) && !Transferable(new ButtonSetting("invented-button", SettingSection.Window, "B", "S", "Go", () => { })),
            "The rows that a file carries were not told from those that stay on the computer.");
        Require(SettingText(toggle, "1") != SettingText(toggle, "0") && SettingText(choice, "b") == "Beta" && SettingText(choice, "z") == "z", "A value was not shown in the words of its row.");
        Require(Changed(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }, new Dictionary<string, string> { ["a"] = "1", ["b"] = "3", ["c"] = "4" }) is ["b", "c"]
            && Changed(new Dictionary<string, string>(), new Dictionary<string, string>()).Count == 0, "The changed values were not found.");
        Require(BackupName(new DateTime(2026, 12, 14, 10, 15, 30, DateTimeKind.Utc)) == "settings-20261214T101530Z.txt", "The backup of the present state has an unexpected name.");
        var lines = ProcessRules.Parse(["# header", rule, "rule\ton\tname=\tpath=x", "garbage", rule.Replace("invented.exe", "second.exe").Replace("Q:\\Invented", "Q:\\Second")], new HashSet<string>());
        Require(lines.Rules.Count == 2 && lines.Skipped == 2, "The rules of a file were not read and counted by the reader of the rules.");
        Require(LeakMuteTable.Parse(["path\tQ:\\a.exe", "name\tb.exe", "bad", "name\t"]).Count == 2, "The muted programs of a file were not read by the reader of the list.");
    }
}

public sealed partial class MainWindow
{
    private bool settingsTransferBusy;

    private static readonly SettingSection TransferSection = new("transfer", Loc.T("Přenos nastavení"));

    private void RegisterTransferSettings()
    {
        settings.Add(new ButtonSetting("export-settings", TransferSection, Loc.T("Exportovat nastavení"),
            Loc.T("Volby nastavení, rozložení tabulek, prahy, zařízení ve Výkonu, pravidla a nehlášené programy do textového souboru."), Loc.T("Exportovat…"), () => _ = ExportSettingsAsync()) {
            Tip = Loc.T("Soubor neobsahuje historii ani poznámky. Cesty z tohoto počítače jsou v něm jen v pravidlech a v seznamu nehlášených programů.")
        });
        settings.Add(new ButtonSetting("import-settings", TransferSection, Loc.T("Importovat nastavení"),
            Loc.T("Načte soubor nastavení. Před změnou uvidíte, co se změní."), Loc.T("Importovat…"), () => _ = ImportSettingsAsync()) {
            Available = () => SessionState.Enabled,
            Tip = Loc.T("Současné nastavení se předtím uloží do složky záloh, ze které ho jde importovat zpět.")
        });
    }

    private bool SettingsTransferBlocked() => settingsTransferBusy || shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy;

    /// <summary>The current state in the form of a settings file.</summary>
    private SettingsDocument CaptureSettings()
    {
        var document = new SettingsDocument([], [], [], []);
        foreach (var row in settings.Rows) {
            if (!SettingsTransfer.Transferable(row)) continue;
            if (row is ToggleSetting toggle) document.Settings[row.Key] = toggle.Get() ? "1" : "0";
            else if (row is ChoiceSetting choice && choice.Get() is { } value && SettingsTransfer.SettingValid(row, value)) document.Settings[row.Key] = value;
        }
        foreach (var (key, _) in SettingsTransfer.LayoutKeys) document.Layout[key] = CurrentLayout(key);
        if (ruleStore is { } store) document.RuleLines.AddRange(store.Rules.Select(ProcessRules.Line));
        document.MuteLines.AddRange(LeakMutes.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        return document;
    }

    private string CurrentLayout(string key) => key switch {
        "columns" => processTable.Columns.Serialize(), "heat" => processTable.Columns.HeatText, "values" => processTable.Columns.PercentText,
        "thresholds" => thresholds.Serialize(), "devices-hidden" => model.Devices.Layout.HiddenText, "devices-order" => model.Devices.Layout.OrderText,
        _ => StartupColumnsText(startupColumns)
    };

    private void ApplyLayout(string key, string value)
    {
        switch (key) {
            case "columns": processTable.Columns.Restore(value); break;
            case "heat": processTable.Columns.RestoreDisplay(value, null); break;
            case "values": processTable.Columns.RestoreDisplay(null, value); break;
            case "thresholds": ApplyThresholds(ThresholdConfig.Parse(value)); break;
            case "devices-hidden": model.RestoreDevices(value.Length == 0 ? null : value, model.Devices.Layout.OrderText); break;
            case "devices-order": model.RestoreDevices(model.Devices.Layout.HiddenText, value.Length == 0 ? null : value); break;
            default: SetStartupColumns(StartupColumnsFrom(value)); break;
        }
    }

    private async Task ExportSettingsAsync()
    {
        if (SettingsTransferBlocked()) return;
        settingsTransferBusy = true;
        try {
            string text = SettingsTransfer.Write(CaptureSettings());
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "nks-settings-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), DefaultFileExtension = ".txt" };
            picker.FileTypeChoices.Add(Loc.T("Nastavení NKS Task Manageru"), new List<string> { ".txt" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            await Task.Run(() => File.WriteAllText(file.Path, text, new UTF8Encoding(false)));
            Note(Loc.F("Nastavení uloženo do souboru {0}.", Path.GetFileName(file.Path)));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException) {
            Note(Loc.F("Nastavení se nepodařilo uložit: {0}", error.Message));
        } finally { settingsTransferBusy = false; }
    }

    private async Task ImportSettingsAsync()
    {
        if (SettingsTransferBlocked() || !SessionState.Enabled) return;
        settingsTransferBusy = true;
        try {
            var picker = new FileOpenPicker(AppWindow.Id) { Title = Loc.T("Soubor nastavení") };
            picker.FileTypeFilter.Add(".txt");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string text;
            try {
                text = await Task.Run(() => {
                    var info = new FileInfo(file.Path);
                    if (info.Length > SettingsTransfer.MaximumBytes) throw new InvalidDataException(Loc.T("Soubor je větší než jakýkoli soubor nastavení."));
                    return File.ReadAllText(file.Path, Encoding.UTF8);
                });
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) {
                await TransferMessageAsync(Loc.T("Importovat nastavení"), Loc.F("Soubor nejde přečíst: {0}", error.Message)); return;
            }
            var (document, problem) = SettingsTransfer.Parse(text);
            if (document is null) { await TransferMessageAsync(Loc.T("Importovat nastavení"), problem ?? ""); return; }
            await ImportDocumentAsync(document);
        } catch (Exception error) when (error is COMException or ArgumentException) {
            Note(Loc.F("Soubor nastavení se nepodařilo vybrat: {0}", error.Message));
        } finally { settingsTransferBusy = false; }
    }

    private async Task TransferMessageAsync(string title, string message)
    {
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = title, XamlRoot = root.XamlRoot, Content = ServiceActionText(message, 0xe9eef0), CloseButtonText = Loc.T("Zavřít"), DefaultButton = ContentDialogButton.Close
        });
        await dialog.ShowAsync();
    }

    /// <summary>Validates the document as the readers of the stored files do, shows what will change and applies it after the present state is kept.</summary>
    private async Task ImportDocumentAsync(SettingsDocument document)
    {
        var current = CaptureSettings();
        var rows = settings.Rows.Where(SettingsTransfer.Transferable).ToDictionary(row => row.Key);
        var changes = new List<(SettingRow Row, string Value)>(); var layout = new List<(string Key, string Title, string Value)>();
        var ignored = new List<string>(); bool restart = false;
        foreach (var (key, value) in document.Settings) {
            if (!rows.TryGetValue(key, out var row) || !SettingsTransfer.SettingValid(row, value)) { ignored.Add(key); continue; }
            if (current.Settings.TryGetValue(key, out var now) && now == value) continue;
            changes.Add((row, value)); restart |= key == "language";
        }
        foreach (var (key, value) in document.Layout) {
            var known = SettingsTransfer.LayoutKeys.FirstOrDefault(item => item.Key == key);
            if (known.Key is null || !SettingsTransfer.LayoutValid(key, value)) { ignored.Add(key); continue; }
            if (current.Layout[key] != value) layout.Add((key, known.Title, value));
        }
        var rules = ProcessRules.Parse(document.RuleLines, ProcessRules.ReadOwnNames());
        bool rulesChange = document.RulesPresent && ruleStore is { } present && ProcessRules.Serialize(rules.Rules) != ProcessRules.Serialize(present.Rules);
        var mutes = LeakMuteTable.Parse(document.MuteLines);
        bool mutesChange = document.MutesPresent && mutes.Serialize() != LeakMutes.Text;
        int skipped = document.Skipped + ignored.Count + rules.Skipped + Math.Max(0, document.MuteLines.Count - mutes.Count);

        var body = new StackPanel { Spacing = 6, MinWidth = 380 };
        void Add(string line, bool muted = false) => body.Children.Add(ServiceActionText(line, muted ? 0x95a4adu : 0xe9eef0u));
        foreach (var (row, value) in changes.Take(14)) Add(Loc.F("{0}: {1} → {2}", row.Title, SettingsTransfer.SettingText(row, current.Settings.GetValueOrDefault(row.Key, "")), SettingsTransfer.SettingText(row, value)));
        if (changes.Count > 14) Add(Loc.F("… a dalších {0} voleb", changes.Count - 14), true);
        foreach (var (_, title, _) in layout) Add(Loc.F("Změní se: {0}", title));
        if (rulesChange) Add(Loc.F("Pravidla: nahradí se {0} pravidel {1} pravidly.", ruleStore!.Rules.Count, rules.Rules.Count));
        if (mutesChange) Add(Loc.F("Nehlášené programy: nahradí se {0} programů {1} programy.", LeakMutes.Count, mutes.Count));
        bool any = changes.Count + layout.Count > 0 || rulesChange || mutesChange;
        if (!any) Add(Loc.T("Soubor nic nemění."));
        if (skipped > 0) Add(Loc.F("Přeskočeno kvůli neplatné hodnotě nebo neznámému řádku: {0}.", skipped), true);
        if (restart) Add(Loc.T("Po restartu aplikace se změní jazyk."), true);
        if (any) Add(Loc.F("Současné nastavení se předtím uloží do složky {0}.", Path.Combine(SessionState.Folder, "backup")), true);
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Importovat nastavení"), XamlRoot = root.XamlRoot, Content = new ScrollViewer { Content = body, MaxHeight = Math.Max(120, Math.Min(460, root.ActualHeight - 280)) },
            PrimaryButtonText = Loc.T("Importovat"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = any
        });
        AutomationProperties.SetAutomationId(dialog, "import-settings-dialog");
        runTaskOpen = true;
        try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return; }
        finally { runTaskOpen = false; }

        // The present state is kept first; when it cannot be written nothing is changed.
        string backup = Path.Combine(SessionState.Folder, "backup", SettingsTransfer.BackupName(DateTime.UtcNow));
        string kept = SettingsTransfer.Write(current);
        if (!await Task.Run(() => SettingsFile.Write(backup, kept))) { Note(Loc.T("Současné nastavení se nepodařilo uložit do složky záloh, nic se nezměnilo.")); return; }
        int failed = 0;
        foreach (var (row, value) in changes) {
            try { if (row is ToggleSetting toggle) toggle.Set(value == "1"); else if (row is ChoiceSetting choice) choice.Set(value); }
            catch (Exception error) when (error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException) { ++failed; }
        }
        foreach (var (key, _, value) in layout) ApplyLayout(key, value);
        // Both lists are owned by the UI thread; their files are small.
        if (rulesChange && ruleStore is { } store && !store.ReplaceAll(rules.Rules)) ++failed;
        if (mutesChange && !LeakMutes.Replace(mutes)) ++failed;
        SaveSession(); RefreshSettings();
        Note(failed == 0 ? restart ? Loc.T("Nastavení je načtené. Jazyk se změní po restartu aplikace.") : Loc.T("Nastavení je načtené.")
            : Loc.F("Nastavení je načtené, ale {0} změn se nepodařilo provést.", failed));
    }
}
