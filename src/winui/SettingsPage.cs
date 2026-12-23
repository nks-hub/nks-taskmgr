using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace NksTaskMgr.WinUI;

/// <summary>A titled group of rows on the settings page; the key names it for automation.</summary>
internal sealed record SettingSection(string Key, string Title)
{
    internal static SettingSection Appearance { get; } = new("appearance", Loc.T("Vzhled"));
    internal static SettingSection Window { get; } = new("window", Loc.T("Okno"));
    internal static SettingSection Processes { get; } = new("processes", Loc.T("Procesy"));
    internal static SettingSection Devices { get; } = new("devices", Loc.T("Zařízení"));
    internal static SettingSection History { get; } = new("history", Loc.T("Historie"));
    internal static SettingSection Rights { get; } = new("rights", Loc.T("Oprávnění"));
    internal static SettingSection Keyboard { get; } = new("keyboard", Loc.T("Klávesnice"));
}

/// <summary>One choice of a <see cref="ChoiceSetting"/>; the getter and the setter exchange its id.</summary>
internal sealed record SettingOption(string Id, string Label);

/// <summary>
/// One row of the settings page: a title, one short sentence and a control. A row holds no value of its own; it reads and
/// writes the state the rest of the application uses, so the page and a menu with the same setting always agree.
/// </summary>
internal abstract record SettingRow(string Key, SettingSection Section, string Title, string Description)
{
    /// <summary>Longer help, shown as the tooltip of the control.</summary>
    internal string? Tip { get; init; }
    /// <summary>Runs each time the page opens, for a row that shows a state it has to read first.</summary>
    internal Action? Opened { get; init; }
    /// <summary>False while the value cannot be changed here; the control is then disabled and the sentence of the row says why.</summary>
    internal Func<bool>? Available { get; init; }
    /// <summary>Automation id of the control when it is not "settings-" and the key.</summary>
    internal string? AutomationId { get; init; }
    /// <summary>Automation id of the sentence, for a row whose sentence is a live state that is read on its own.</summary>
    internal string? SentenceId { get; init; }
    /// <summary>Automation id and label of the reset button, for a row where the default has a name of its own.</summary>
    internal string? ResetId { get; init; }
    internal string? ResetLabel { get; init; }
    /// <summary>Builds what the row shows under its sentence over its whole width, for a setting that is a list.</summary>
    internal Func<FrameworkElement>? Below { get; init; }
    internal string ControlId => AutomationId ?? "settings-" + Key;
    internal virtual bool HasDefault => false;
    internal virtual bool AtDefault => true;
    /// <summary>The reset button is offered only while the value differs from a known default.</summary>
    internal bool CanReset => HasDefault && !AtDefault;
    internal virtual void Reset() { }
}

/// <summary>An on/off row; a null default leaves it without the reset button.</summary>
internal sealed record ToggleSetting(string Key, SettingSection Section, string Title, string Description, Func<bool> Get, Action<bool> Set, bool? Default = false)
    : SettingRow(Key, Section, Title, Description)
{
    internal override bool HasDefault => Default is not null;
    internal override bool AtDefault => Get() == Default;
    internal override void Reset() { if (Default is { } value) Set(value); }
}

/// <summary>A row with a drop-down list; a null default leaves it without the reset button.</summary>
internal sealed record ChoiceSetting(string Key, SettingSection Section, string Title, string Description, IReadOnlyList<SettingOption> Options,
    Func<string> Get, Action<string> Set, string? Default = null) : SettingRow(Key, Section, Title, Description)
{
    internal override bool HasDefault => Default is not null;
    internal override bool AtDefault => Get() == Default;
    internal override void Reset() { if (Default is not null) Set(Default); }
}

/// <summary>A row whose button opens a dialog or runs a command.</summary>
internal sealed record ButtonSetting(string Key, SettingSection Section, string Title, string Description, string Caption, Action Invoke)
    : SettingRow(Key, Section, Title, Description);

/// <summary>
/// A row whose owner builds the control, for a value none of the stock controls edits. <paramref name="Refresh"/> shows the
/// current value in it; with <paramref name="IsDefault"/> and <paramref name="Restore"/> the row has the reset button.
/// </summary>
internal sealed record CustomSetting(string Key, SettingSection Section, string Title, string Description, Func<Control> Build, Action Refresh,
    Func<bool>? IsDefault = null, Action? Restore = null) : SettingRow(Key, Section, Title, Description)
{
    internal override bool HasDefault => IsDefault is not null && Restore is not null;
    internal override bool AtDefault => IsDefault?.Invoke() ?? true;
    internal override void Reset() => Restore?.Invoke();
}

/// <summary>The rows of the settings page in registration order; the page builds itself from this list.</summary>
internal sealed class SettingsRegistry
{
    private readonly List<SettingRow> rows = [];
    internal IReadOnlyList<SettingRow> Rows => rows;

    /// <summary>Adds a row; a repeated or malformed key is a programming error and throws.</summary>
    internal void Add(SettingRow row)
    {
        if (!ValidKey(row.Key) || !ValidKey(row.Section.Key))
            throw new ArgumentException("Setting and section keys are lower-case ASCII words joined by hyphens: " + row.Key, nameof(row));
        if (rows.Any(other => other.Key == row.Key)) throw new ArgumentException("The setting key is registered twice: " + row.Key, nameof(row));
        if (row is ChoiceSetting choice && (choice.Options.Count == 0
            || choice.Options.Select(option => option.Id).Distinct(StringComparer.Ordinal).Count() != choice.Options.Count
            || choice.Default is { } id && choice.Options.All(option => option.Id != id)))
            throw new ArgumentException("The choices of a setting are empty, repeated or lack the default: " + row.Key, nameof(row));
        rows.Add(row);
    }

    internal static bool ValidKey(string key) => key.Length > 0 && key[0] != '-' && key[^1] != '-' && !key.Contains("--", StringComparison.Ordinal)
        && key.All(letter => letter is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    /// <summary>Sections in the order of their first row, each with its rows in registration order.</summary>
    internal List<(SettingSection Section, List<SettingRow> Rows)> Sections()
    {
        var sections = new List<(SettingSection Section, List<SettingRow> Rows)>();
        foreach (var row in rows) {
            int index = sections.FindIndex(section => section.Section.Key == row.Section.Key);
            if (index < 0) { index = sections.Count; sections.Add((row.Section, [])); }
            sections[index].Rows.Add(row);
        }
        return sections;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static bool Refused(Action add) { try { add(); } catch (ArgumentException) { return true; } return false; }
        Require(SettingsSearch.Fold("Vždy NAVRCHU") == "vzdy navrchu" && SettingsSearch.Fold("Příliš žluťoučký kůň") == "prilis zlutoucky kun"
            && SettingsSearch.Fold("Zażółć gęślą jaźń") == "zazolc gesla jazn" && SettingsSearch.Fold("Größe, Straße") == "grosse, strasse"
            && SettingsSearch.Fold("ľúbozvučný") == "lubozvucny" && SettingsSearch.Fold("") == "", "The settings search keeps case or diacritics.");

        bool top = false, pinned = false; string theme = "system";
        var window = new SettingSection("window", "Okno"); var look = new SettingSection("look", "Vzhled");
        var onTop = new ToggleSetting("always-on-top", window, "Vždy navrchu", "Okno zůstane nad ostatními okny.", () => top, value => top = value);
        var themes = new ChoiceSetting("theme", look, "Motiv", "Světlé nebo tmavé barvy.", [new("system", "Podle Windows"), new("dark", "Tmavý")], () => theme, value => theme = value, "system");
        var shortcuts = new ButtonSetting("shortcuts", window, "Klávesové zkratky", "Přehled zkratek.", "Zobrazit", () => { });
        var state = new ToggleSetting("pinned", look, "Připnuto", "Bez výchozí hodnoty.", () => pinned, value => pinned = value, null);
        var registry = new SettingsRegistry();
        foreach (var row in new SettingRow[] { onTop, themes, shortcuts, state }) registry.Add(row);
        var sections = registry.Sections();
        Require(registry.Rows.Count == 4 && sections.Count == 2 && sections[0].Section.Key == "window" && string.Join(' ', sections[0].Rows.Select(row => row.Key)) == "always-on-top shortcuts"
            && sections[1].Section.Key == "look" && string.Join(' ', sections[1].Rows.Select(row => row.Key)) == "theme pinned", "Settings rows lost their section or their registration order.");
        Require(Refused(() => registry.Add(onTop with { Title = "Znovu" })) && Refused(() => registry.Add(shortcuts with { Key = "Shortcuts" }))
            && Refused(() => registry.Add(shortcuts with { Key = "a--b" })) && Refused(() => registry.Add(shortcuts with { Key = "-a" }))
            && Refused(() => registry.Add(shortcuts with { Key = "a_b" })) && Refused(() => registry.Add(shortcuts with { Key = "" }))
            && Refused(() => registry.Add(shortcuts with { Key = "other", Section = new SettingSection("Okno", "Okno") }))
            && Refused(() => registry.Add(themes with { Key = "theme-2", Default = "light" }))
            && Refused(() => registry.Add(themes with { Key = "theme-3", Options = [new("dark", "Tmavý"), new("dark", "Tmavý")], Default = null }))
            && Refused(() => registry.Add(themes with { Key = "theme-4", Options = [], Default = null })) && registry.Rows.Count == 4,
            "A repeated or malformed setting was registered.");
        Require(ValidKey("replace-task-manager") && ValidKey("cpu2") && !ValidKey("a-") && !ValidKey("á"), "Setting keys are not limited to ASCII kebab case.");

        Require(onTop.HasDefault && !onTop.CanReset && themes.HasDefault && !themes.CanReset && !shortcuts.HasDefault && !shortcuts.CanReset && !state.HasDefault,
            "A setting at its default, or one without a default, offers the reset.");
        top = pinned = true; theme = "dark";
        Require(onTop.CanReset && themes.CanReset && !state.CanReset && !shortcuts.CanReset, "The reset does not follow the difference from the default.");
        onTop.Reset(); themes.Reset(); state.Reset(); shortcuts.Reset();
        Require(!top && theme == "system" && pinned && !onTop.CanReset && !themes.CanReset, "The reset did not restore the default through the setter.");

        string text = SettingsSearch.Haystack(onTop);
        Require(SettingsSearch.Matches(text, SettingsSearch.Words("VZDY navrch")) && SettingsSearch.Matches(text, SettingsSearch.Words("  navrchu   vždy "))
            && SettingsSearch.Matches(text, SettingsSearch.Words("ostatnimi")) && SettingsSearch.Matches(text, SettingsSearch.Words(""))
            && SettingsSearch.Matches(text, SettingsSearch.Words(" \t ")) && !SettingsSearch.Matches(text, SettingsSearch.Words("vzdy motiv"))
            && !SettingsSearch.Matches(text, SettingsSearch.Words("always-on-top")) && SettingsSearch.Matches(SettingsSearch.Haystack(themes), SettingsSearch.Words("BARVY mot")),
            "The settings search does not match the title and the sentence by words.");

        const VirtualKey comma = SettingsKeys.Comma;
        Require(SettingsKeys.Action(comma, true, false, false, false, false) == SettingsKey.Open && SettingsKeys.Action(comma, true, false, true, false, true) == SettingsKey.FocusSearch
            && SettingsKeys.Action(comma, false, false, false, false, false) == SettingsKey.None && SettingsKeys.Action(comma, true, true, false, false, false) == SettingsKey.None
            && SettingsKeys.Action(comma, true, false, false, true, false) == SettingsKey.None, "Ctrl+, does not open the settings, or opens them under a dialog.");
        Require(SettingsKeys.Action(VirtualKey.Escape, false, false, true, false, false) == SettingsKey.Close
            && SettingsKeys.Action(VirtualKey.Escape, false, false, true, false, true) == SettingsKey.ClearSearch
            && SettingsKeys.Action(VirtualKey.Escape, false, false, true, true, false) == SettingsKey.None
            && SettingsKeys.Action(VirtualKey.Escape, false, false, false, false, false) == SettingsKey.None
            && SettingsKeys.Action(VirtualKey.Escape, true, false, true, false, false) == SettingsKey.None, "Esc does not leave the settings in the right order.");
        Require(SettingsKeys.Action(VirtualKey.F, true, false, true, false, false) == SettingsKey.FocusSearch && SettingsKeys.Action(VirtualKey.F, true, false, false, false, false) == SettingsKey.None
            && SettingsKeys.Action(VirtualKey.F, false, false, true, false, false) == SettingsKey.None && SettingsKeys.Action(VirtualKey.F5, false, false, true, false, false) == SettingsKey.Swallow
            && SettingsKeys.Action(VirtualKey.F5, false, false, false, false, false) == SettingsKey.None
            && SettingsKeys.Action(VirtualKey.Number3, true, false, true, false, false) == SettingsKey.None
            && SettingsKeys.Action(VirtualKey.Tab, true, false, true, false, false) == SettingsKey.None,
            "The settings take a key that belongs to the views, or let a hidden view act on one.");
    }
}

/// <summary>Matching of the settings search: case and diacritics do not matter and every typed word has to occur.</summary>
internal static class SettingsSearch
{
    internal static string Fold(string text)
    {
        string source;
        // Text with a lone surrogate cannot be decomposed; it is compared as typed.
        try { source = text.Normalize(NormalizationForm.FormD); } catch (ArgumentException) { source = text; }
        var folded = new StringBuilder(source.Length);
        foreach (char letter in source) {
            if (CharUnicodeInfo.GetUnicodeCategory(letter) == UnicodeCategory.NonSpacingMark) continue;
            // Letters that Unicode does not decompose into a base letter and a mark.
            switch (letter) {
                case 'ł' or 'Ł': folded.Append('l'); break;
                case 'đ' or 'Đ': folded.Append('d'); break;
                case 'ø' or 'Ø': folded.Append('o'); break;
                case 'ß': folded.Append("ss"); break;
                default: folded.Append(char.ToLowerInvariant(letter)); break;
            }
        }
        return folded.ToString();
    }

    internal static string[] Words(string query) => Fold(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The folded text a row is searched in: its title and its sentence.</summary>
    internal static string Haystack(SettingRow row) => Fold(row.Title + "\n" + row.Description);

    internal static bool Matches(string haystack, string[] words)
    {
        foreach (string word in words) if (!haystack.Contains(word, StringComparison.Ordinal)) return false;
        return true;
    }
}

internal enum SettingsKey { None, Open, Close, ClearSearch, FocusSearch, Swallow }

/// <summary>What a pressed key means for the settings page; every other key keeps its meaning in the window.</summary>
internal static class SettingsKeys
{
    internal const VirtualKey Comma = (VirtualKey)188;

    /// <summary>
    /// Maps a key to its action. <paramref name="other"/> means Shift, Alt or a Windows key is down, <paramref name="modal"/> that a dialog,
    /// a menu or a drop-down list is open and owns Esc, and <paramref name="searchText"/> that the focus is in the search box and it holds text.
    /// </summary>
    internal static SettingsKey Action(VirtualKey key, bool control, bool other, bool open, bool modal, bool searchText)
    {
        if (modal || other) return SettingsKey.None;
        if (key == Comma && control) return open ? SettingsKey.FocusSearch : SettingsKey.Open;
        if (!open) return SettingsKey.None;
        if (key == VirtualKey.Escape && !control) return searchText ? SettingsKey.ClearSearch : SettingsKey.Close;
        if (key == VirtualKey.F && control) return SettingsKey.FocusSearch;
        // The view under the settings must not reload unseen.
        return key == VirtualKey.F5 ? SettingsKey.Swallow : SettingsKey.None;
    }
}

public sealed partial class MainWindow
{
    private sealed record SettingRowView(SettingRow Row, Grid Line, Control Control, TextBlock Description, Button? Reset, string Haystack, Action Refresh);

    /// <summary>Rows of the settings page. Any part of the window adds its rows here, before or after the page was first shown.</summary>
    private readonly SettingsRegistry settings = new();
    private readonly Grid settingsPage = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(16, 0, 16, 8) };
    private readonly Grid settingsHeader = new() { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox settingsSearch = new() { Width = 220, Height = 30, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font,
        PlaceholderText = Loc.T("Hledat v nastavení"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer settingsScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 20, 0) };
    private readonly StackPanel settingsSections = new() { Spacing = 20, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 8) };
    private readonly TextBlock settingsEmpty = Label("", 12, 0x95a4ad);
    private readonly List<SettingRowView> settingRows = [];
    private readonly List<(StackPanel Panel, List<SettingRowView> Rows)> settingSections = [];
    private readonly List<ComboBox> settingChoices = [];
    private readonly Dictionary<string, string> settingNotes = new(StringComparer.Ordinal);
    private MenuFlyout? appearanceMenu;
    private bool settingsOpen, settingsUpdating;
    private int settingsBuilt = -1;

    /// <summary>Lays out the settings page beside the sidebar; its rows are built from the registry when it first opens.</summary>
    private void ConfigureSettings()
    {
        settingsPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) }); settingsPage.RowDefinitions.Add(new RowDefinition());
        settingsHeader.ColumnDefinitions.Add(new ColumnDefinition()); settingsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = Label(Loc.T("Nastavení"), 16, 0xe9eef0); title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        settingsHeader.Children.Add(title);
        AutomationProperties.SetAutomationId(settingsSearch, "settings-search");
        AutomationProperties.SetName(settingsSearch, Loc.T("Hledat v nastavení"));
        AutomationProperties.SetAcceleratorKey(settingsSearch, "Ctrl+F");
        settingsSearch.TextChanged += (_, _) => FilterSettings();
        settingsSearch.KeyDown += (_, args) => {
            if (args.Key is not (VirtualKey.Down or VirtualKey.Enter) || settingRows.Find(row => row.Line.Visibility == Visibility.Visible) is not { } first) return;
            first.Control.Focus(FocusState.Keyboard); args.Handled = true;
        };
        Grid.SetColumn(settingsSearch, 1); settingsHeader.Children.Add(settingsSearch);
        settingsPage.Children.Add(settingsHeader);
        settingsEmpty.TextWrapping = TextWrapping.Wrap; settingsEmpty.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(settingsEmpty, "settings-empty");
        settingsScroll.Content = settingsSections;
        AutomationProperties.SetAutomationId(settingsScroll, "settings-page");
        AutomationProperties.SetName(settingsScroll, Loc.T("Nastavení"));
        Grid.SetRow(settingsScroll, 1); settingsPage.Children.Add(settingsScroll);
        settingsPage.SizeChanged += (_, args) => ResizeSettings(args.NewSize.Width);
        // Placed right after the view area, so Tab reaches the page before the status bar below it.
        Grid.SetRow(settingsPage, 1); Grid.SetRowSpan(settingsPage, 2); Grid.SetColumn(settingsPage, 1); root.Children.Insert(root.Children.IndexOf(page) + 1, settingsPage);
        root.PreviewKeyDown += (_, args) => {
            if (args.Handled || args.Key is not (SettingsKeys.Comma or VirtualKey.Escape or VirtualKey.F or VirtualKey.F5)) return;
            bool other = ShortcutModifier(VirtualKey.Shift) || ShortcutModifier(VirtualKey.Menu) || ShortcutModifier(VirtualKey.LeftWindows) || ShortcutModifier(VirtualKey.RightWindows);
            switch (SettingsKeys.Action(args.Key, ShortcutModifier(VirtualKey.Control), other, settingsOpen, SettingsModal(),
                settingsSearch.FocusState != FocusState.Unfocused && settingsSearch.Text.Length > 0)) {
                case SettingsKey.Open or SettingsKey.FocusSearch: ShowSettings(); break;
                case SettingsKey.Close: ShowView(view); FocusViewList(false); break;
                case SettingsKey.ClearSearch: settingsSearch.Text = ""; break;
                case SettingsKey.Swallow: break;
                default: return;
            }
            args.Handled = true;
        };
        void Recolor() { if (settingsOpen) MarkSettingsOpen(true); }
        Appearance.Changed += Recolor; Closed += (_, _) => Appearance.Changed -= Recolor;
    }

    /// <summary>True while a dialog, the gear menu or a drop-down list of the page is open; Esc then belongs to it.</summary>
    private bool SettingsModal() => shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy
        || appearanceMenu is { IsOpen: true } || settingChoices.Exists(choice => choice.IsDropDownOpen) || hotkeyCapture;

    /// <summary>Keeps the rows in one readable column; the scroll bar has its gutter on the right.</summary>
    private void ResizeSettings(double available)
    {
        double width = Math.Min(720, Math.Max(0, available - 20));
        if (settingsSections.Width != width) settingsHeader.Width = settingsSections.Width = width;
    }

    private void BuildSettingRows()
    {
        settingsSections.Children.Clear(); settingRows.Clear(); settingSections.Clear(); settingChoices.Clear();
        settingsSections.Children.Add(settingsEmpty);
        foreach (var (section, rows) in settings.Sections()) {
            var panel = new StackPanel();
            var caption = HardwareFactRows.Text(section.Title, 0xe9eef0, 13);
            caption.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; caption.Margin = new Thickness(0, 0, 0, 2);
            AutomationProperties.SetHeadingLevel(caption, AutomationHeadingLevel.Level2);
            AutomationProperties.SetAutomationId(caption, "settings-section-" + section.Key);
            panel.Children.Add(caption);
            var views = new List<SettingRowView>(rows.Count);
            foreach (var row in rows) {
                var view = BuildSettingRow(row);
                views.Add(view); settingRows.Add(view); panel.Children.Add(view.Line);
            }
            settingSections.Add((panel, views)); settingsSections.Children.Add(panel);
        }
        settingsBuilt = settings.Rows.Count;
    }

    private SettingRowView BuildSettingRow(SettingRow row)
    {
        var line = new Grid { ColumnSpacing = 12, MinHeight = 44, Padding = new Thickness(0, 4, 0, 4) };
        line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        var title = HardwareFactRows.Text(row.Title, 0xe9eef0);
        var description = HardwareFactRows.Text(settingNotes.GetValueOrDefault(row.Key, row.Description), 0x95a4ad, 11);
        // The control carries the title as its name and the sentence as its help text, so the two texts stay out of the automation tree.
        AutomationProperties.SetAccessibilityView(title, AccessibilityView.Raw);
        if (row.SentenceId is { } sentence) AutomationProperties.SetAutomationId(description, sentence);
        else AutomationProperties.SetAccessibilityView(description, AccessibilityView.Raw);
        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(title); texts.Children.Add(description); line.Children.Add(texts);
        Control control; Action refresh;
        switch (row) {
            case ToggleSetting toggle: {
                var box = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0 };
                // The comparison also stops the event a refresh raises when it corrects the switch.
                box.Toggled += (_, _) => { if (!settingsUpdating && box.IsOn != toggle.Get()) { toggle.Set(box.IsOn); RefreshSettings(); } };
                control = box; refresh = () => { bool on = toggle.Get(); if (box.IsOn != on) box.IsOn = on; };
                break;
            }
            case ChoiceSetting choice: {
                var box = new ComboBox { Width = 200, Height = 30, MinHeight = 0, FontSize = 12, FontFamily = UiTypography.Font };
                foreach (var option in choice.Options) box.Items.Add(new ComboBoxItem { Content = option.Label });
                box.SelectionChanged += (_, _) => {
                    if (settingsUpdating || box.SelectedIndex < 0 || choice.Options[box.SelectedIndex].Id == choice.Get()) return;
                    choice.Set(choice.Options[box.SelectedIndex].Id); RefreshSettings();
                };
                settingChoices.Add(box);
                control = box; refresh = () => {
                    string id = choice.Get(); int index = -1;
                    for (int i = 0; i < choice.Options.Count && index < 0; ++i) if (choice.Options[i].Id == id) index = i;
                    if (box.SelectedIndex != index) box.SelectedIndex = index;
                };
                break;
            }
            case ButtonSetting button: {
                var box = Button(button.Caption);
                box.Click += (_, _) => button.Invoke();
                control = box; refresh = () => { };
                break;
            }
            case CustomSetting custom: control = custom.Build(); refresh = custom.Refresh; break;
            default: throw new ArgumentException("The settings page has no control for " + row.GetType().Name + ".", nameof(row));
        }
        control.HorizontalAlignment = HorizontalAlignment.Right; control.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(control, row.ControlId);
        AutomationProperties.SetName(control, row.Title);
        AutomationProperties.SetHelpText(control, description.Text);
        if (row.Tip is { } tip) ToolTipService.SetToolTip(control, tip);
        Grid.SetColumn(control, 1); line.Children.Add(control);
        Button? reset = null;
        if (row.HasDefault) {
            reset = new Button {
                Content = new Viewbox { Width = 13, Height = 13, Stretch = Stretch.Uniform, Child = new SymbolIcon(Symbol.Undo) },
                Width = 28, Height = 26, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = Display.Brush(0x95a4ad),
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(reset, row.ResetId ?? "settings-reset-" + row.Key);
            AutomationProperties.SetName(reset, row.ResetLabel ?? Loc.F("Obnovit výchozí: {0}", row.Title));
            ToolTipService.SetToolTip(reset, row.ResetLabel ?? Loc.T("Obnovit výchozí"));
            // The button hides once the value is back at its default, so the focus moves to the control first.
            reset.Click += (_, _) => { control.Focus(FocusState.Programmatic); row.Reset(); RefreshSettings(); };
            Grid.SetColumn(reset, 2); line.Children.Add(reset);
        }
        if (row.Below is { } build) {
            // The first row keeps the height the texts and the control have in a row without a list.
            line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 36 }); line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var below = build();
            Grid.SetRow(below, 1); Grid.SetColumnSpan(below, 3); line.Children.Add(below);
        }
        return new SettingRowView(row, line, control, description, reset, SettingsSearch.Haystack(row), refresh);
    }

    /// <summary>
    /// Reads every value again through its row. It runs after a row changed a value and after the gear menu closed, and the
    /// menu reads the same state when it opens, so neither can show a stale value.
    /// </summary>
    private void RefreshSettings()
    {
        if (!settingsOpen) return;
        settingsUpdating = true;
        try {
            foreach (var view in settingRows) {
                view.Refresh();
                bool available = view.Row.Available?.Invoke() ?? true;
                if (view.Control.IsEnabled != available) view.Control.IsEnabled = available;
                if (view.Reset is { } reset) SetVisible(reset, view.Row.CanReset);
            }
        } finally { settingsUpdating = false; }
    }

    /// <summary>Shows a live state in place of the sentence of a row, such as what the Task Manager replacement is set to right now.</summary>
    private void SetSettingNote(string key, string text)
    {
        settingNotes[key] = text;
        if (settingRows.Find(row => row.Row.Key == key) is not { } view || view.Description.Text == text) return;
        view.Description.Text = text; AutomationProperties.SetHelpText(view.Control, text);
    }

    private void FilterSettings()
    {
        string[] words = SettingsSearch.Words(settingsSearch.Text);
        int shown = 0;
        foreach (var (panel, rows) in settingSections) {
            int matches = 0;
            foreach (var row in rows) {
                bool match = SettingsSearch.Matches(row.Haystack, words);
                SetVisible(row.Line, match);
                if (match) ++matches;
            }
            SetVisible(panel, matches > 0); shown += matches;
        }
        string empty = shown > 0 ? "" : Loc.F("Hledání „{0}“ nic nenašlo. Esc v poli hledání ho vymaže.", settingsSearch.Text.Trim());
        if (settingsEmpty.Text == empty) return;
        // Announced when it appears, not on every typed letter that only changes the quoted query.
        bool appears = settingsEmpty.Text.Length == 0;
        settingsEmpty.Text = empty; SetVisible(settingsEmpty, empty.Length > 0);
        if (appears) Announce(settingsEmpty, AutomationLiveSetting.Polite);
    }

    /// <summary>
    /// Shows the settings in the content area. The open view stays the current one underneath: the session, a restart as
    /// administrator and Ctrl+Tab keep counting from it, and leaving the settings returns to it.
    /// </summary>
    private void ShowSettings()
    {
        if (!settingsOpen) {
            if (compactView) SetCompactView(false);
            if (settingsBuilt != settings.Rows.Count) BuildSettingRows();
            settingsOpen = true; model.SetHeld(false); LayoutProcessPanel();
            ResizeSettings(page.ActualWidth);
            page.Visibility = shellHeader.Visibility = Visibility.Collapsed; settingsPage.Visibility = Visibility.Visible;
            MarkNavigation(NavButton(view), false); MarkSettingsOpen(true);
            if (settingsSearch.Text.Length > 0) settingsSearch.Text = "";
            FilterSettings(); RefreshSettings();
            // The page was collapsed; it has to be measured again before it can scroll back to its first row.
            if (settingsScroll.IsLoaded) { settingsScroll.UpdateLayout(); settingsScroll.ChangeView(null, 0, null, true); }
            foreach (var row in settings.Rows) row.Opened?.Invoke();
        }
        FocusSettingsSearch();
    }

    /// <summary>Uncovers the view under the settings; every view switch passes through here, so any of them leaves the settings.</summary>
    private void HideSettings()
    {
        if (!settingsOpen) return;
        settingsOpen = false; EndHotkeyCapture();
        settingsPage.Visibility = Visibility.Collapsed; page.Visibility = Visibility.Visible;
        shellHeader.Visibility = compactView ? Visibility.Collapsed : Visibility.Visible;
        MarkSettingsOpen(false); MarkNavigation(NavButton(view), true);
    }

    private void MarkSettingsOpen(bool open)
    {
        appearance.Background = Display.Brush(open ? 0x28343bu : 0x1d252au);
        // On the high contrast Highlight fill the icon needs HighlightText, like the label of the selected view.
        if (open && Appearance.IsHighContrast) appearance.Foreground = Display.Brush(ThemePalette.SelectedLabel);
        else appearance.ClearValue(Control.ForegroundProperty);
    }

    /// <summary>
    /// Puts the focus into the search box. The page was just made visible and the gear menu returns the focus to its button
    /// while it closes, so the focus is set again until it has stayed in the box.
    /// </summary>
    private void FocusSettingsSearch()
    {
        int attempts = 0, held = 0;
        var retry = DispatcherQueue.CreateTimer(); retry.Interval = TimeSpan.FromMilliseconds(50);
        retry.Tick += (_, _) => {
            if (mainClosed || !settingsOpen || ++attempts > 8) { retry.Stop(); return; }
            if (settingsSearch.FocusState == FocusState.Unfocused) { held = 0; settingsSearch.Focus(FocusState.Programmatic); }
            else if (++held >= 2) retry.Stop();
        };
        settingsSearch.Focus(FocusState.Programmatic); retry.Start();
    }

    /// <summary>Opens the settings page in the live window and checks its rows, the search and the return to the open view.</summary>
    private void CheckSettingsPage()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var before = view; string argument = CurrentViewArgument();
        ShowSettings(); root.UpdateLayout();
        LayoutAudit.Smoke("settings", root);
        Require(settingsOpen && view == before && CurrentViewArgument() == argument && settingsPage.Visibility == Visibility.Visible
            && page.Visibility == Visibility.Collapsed && shellHeader.Visibility == Visibility.Collapsed, "The settings page did not cover the open view, or replaced it.");
        Require(settingRows.Count == settings.Rows.Count && settingRows.Count >= 9 && settingSections.Count >= 4
            && settingRows.Select(row => row.Row.Key).Distinct().Count() == settingRows.Count, "The settings page did not build one row per registered setting.");
        foreach (var row in settingRows) {
            Require(AutomationProperties.GetAutomationId(row.Control) == row.Row.ControlId && AutomationProperties.GetName(row.Control).StartsWith(row.Row.Title, StringComparison.Ordinal)
                && row.Row.Title.Length > 0 && row.Row.Description.Length > 0, "A settings control lost its id or its accessible name: " + row.Row.Key);
            Require((row.Reset is not null) == row.Row.HasDefault && (row.Reset?.Visibility == Visibility.Visible) == row.Row.CanReset,
                "The reset button does not follow the difference from the default: " + row.Row.Key);
        }
        foreach (string key in new[] { "theme", "language", "always-on-top", "minimize-on-use", "start-page", "always-elevated", "replace-task-manager", "shortcuts" })
            Require(settingRows.Exists(row => row.Row.Key == key), "The settings page lacks the row " + key + ".");
        foreach (var (key, id) in new[] { ("close-to-tray", "setting-close-to-tray"), ("autostart", "setting-autostart"), ("hotkey", "setting-hotkey") })
            Require(settingRows.Find(row => row.Row.Key == key) is { } named && AutomationProperties.GetAutomationId(named.Control) == id, "The settings page lacks the background setting " + key + ".");
        Require(settingRows.Find(row => row.Row.Key == "hotkey") is { Reset: { } clear } && AutomationProperties.GetAutomationId(clear) == "setting-hotkey-clear"
            && !hotkeyCapture && !GlobalHotkey.Registered, "The global shortcut row lost its clear button, or the check captured or registered a shortcut.");
        var onTop = settingRows.Find(row => row.Row.Key == "always-on-top")!;
        settingsSearch.Text = SettingsSearch.Fold(onTop.Row.Title).ToUpperInvariant(); FilterSettings();
        Require(onTop.Line.Visibility == Visibility.Visible && settingRows.Exists(row => row.Line.Visibility == Visibility.Collapsed)
            && settingSections.All(section => (section.Panel.Visibility == Visibility.Visible) == section.Rows.Exists(row => row.Line.Visibility == Visibility.Visible))
            && settingsEmpty.Visibility == Visibility.Collapsed, "The settings search did not narrow the rows and their sections.");
        settingsSearch.Text = "qzxjq9731"; FilterSettings();
        Require(settingRows.TrueForAll(row => row.Line.Visibility == Visibility.Collapsed) && settingSections.TrueForAll(section => section.Panel.Visibility == Visibility.Collapsed)
            && settingsEmpty.Visibility == Visibility.Visible && settingsEmpty.Text.Length > 0, "An empty settings search result shows no line.");
        settingsSearch.Text = ""; FilterSettings();
        Require(settingRows.TrueForAll(row => row.Line.Visibility == Visibility.Visible) && settingsEmpty.Visibility == Visibility.Collapsed, "Clearing the settings search did not bring the rows back.");
        ShowView(before);
        Require(!settingsOpen && view == before && settingsPage.Visibility == Visibility.Collapsed && page.Visibility == Visibility.Visible
            && shellHeader.Visibility == (compactView ? Visibility.Collapsed : Visibility.Visible), "A view switch did not leave the settings page.");
        App.Trace($"Settings page passed: {settingRows.Count} rows in {settingSections.Count} sections, search and return to {before}");
    }
}
