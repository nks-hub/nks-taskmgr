using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace NksTaskMgr.WinUI;

internal enum AppAppearance { System, Light, Dark }

internal static class Appearance
{
    private static readonly string preferencePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr", "appearance.txt");
    private static readonly UISettings system = new();
    private static readonly AccessibilitySettings accessibility = new();
    private static DispatcherQueue? dispatcher;
    internal static AppAppearance Preference { get; private set; } = ReadPreference();
    internal static bool IsDark { get; private set; } = ResolveDark();
    internal static bool IsHighContrast { get; private set; } = accessibility.HighContrast;
    internal static ElementTheme Theme => IsDark ? ElementTheme.Dark : ElementTheme.Light;
    internal static event Action? Changed;

    static Appearance()
    {
        // Windows raises this for theme and high contrast changes alike; Apply ignores unchanged states.
        system.ColorValuesChanged += (_, _) => dispatcher?.TryEnqueue(Apply);
    }

    internal static Windows.UI.Color SystemColor(UIElementType type) => system.UIElementColor(type);

    private static bool ResolveDark()
    {
        if (Preference != AppAppearance.System) return Preference == AppAppearance.Dark;
        var color = system.GetColorValue(UIColorType.Background);
        return color.R + color.G + color.B < 384;
    }

    private static void Apply()
    {
        bool dark = ResolveDark(), contrast = accessibility.HighContrast;
        if (IsDark == dark && IsHighContrast == contrast) return;
        IsDark = dark; IsHighContrast = contrast; ThemePalette.Refresh(); Changed?.Invoke();
    }

    internal static bool Select(AppAppearance preference)
    {
        Preference = preference; Apply();
        return SettingsFile.Write(preferencePath, preference.ToString());
    }

    private static AppAppearance ReadPreference()
    {
        try {
            using var reader = new StreamReader(preferencePath);
            Span<char> value = stackalloc char[32];
            int length = reader.ReadBlock(value);
            if (reader.EndOfStream && Enum.TryParse<AppAppearance>(value[..length].Trim(), out var preference)
                && Enum.IsDefined(preference)) return preference;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            // Unreadable preferences follow Windows without requiring write access at startup.
        }
        return AppAppearance.System;
    }

    internal static void Attach(Window window, FrameworkElement content)
    {
        dispatcher ??= window.DispatcherQueue;
        Apply();
        ThemePalette.AddButtonStates(content.Resources);
        void Update() {
            content.RequestedTheme = Theme;
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var bar = window.AppWindow.TitleBar;
            var background = ThemePalette.Color(0x12181c); var foreground = ThemePalette.Color(0x95a4ad);
            bar.BackgroundColor = bar.InactiveBackgroundColor = background;
            bar.ForegroundColor = bar.InactiveForegroundColor = foreground;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = background;
            bar.ButtonForegroundColor = bar.ButtonInactiveForegroundColor = foreground;
            bar.ButtonHoverBackgroundColor = ThemePalette.Color(0x232d34);
            bar.ButtonHoverForegroundColor = ThemePalette.Color(0xe9eef0);
            bar.ButtonPressedBackgroundColor = ThemePalette.Color(0x28343b);
            bar.ButtonPressedForegroundColor = ThemePalette.Color(0xe9eef0);
        }
        Update(); Changed += Update;
        window.Closed += (_, _) => Changed -= Update;
    }

    /// <summary>The dialog made by <see cref="Dialog"/> that is open now, so the layout walk can close what it opened.</summary>
    internal static ContentDialog? OpenDialog { get; private set; }

    internal static ContentDialog Dialog(ContentDialog dialog)
    {
        void Update() => dialog.RequestedTheme = Theme;
        Update(); dialog.Opened += (_, _) => { Update(); Changed += Update; OpenDialog = dialog; };
        dialog.Closed += (_, _) => { Changed -= Update; if (ReferenceEquals(OpenDialog, dialog)) OpenDialog = null; };
        return dialog;
    }
}

public sealed partial class MainWindow
{
    private readonly Button appearance = Button(Loc.T("Nastavení"));
    private bool shortcutsOpen;

    /// <summary>Lists the keyboard shortcuts; F1 or the settings menu opens it.</summary>
    private async Task ShowShortcutsAsync()
    {
        // A process, service or session action can open its own dialog after an await; a second open ContentDialog throws.
        if (shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy) return;
        shortcutsOpen = true;
        try {
            (string Keys, string Text)[] rows = [
                (Loc.T("Ctrl+1 … Ctrl+9"), Loc.T("Přepnout pohled podle pořadí v levém panelu")),
                (Loc.T("Ctrl+Tab, Ctrl+Shift+Tab"), Loc.T("Další nebo předchozí pohled v pořadí levého panelu")),
                (Loc.T("Ctrl+F"), Loc.T("Hledat; šipka dolů nebo Enter přejde do seznamu, Esc hledání vymaže")),
                (Loc.T("Ctrl+N"), Loc.T("Spustit novou úlohu")),
                (Loc.T("Ctrl+P"), Loc.T("Pozastavit nebo obnovit sběr hodnot")),
                (Loc.T("Ctrl+,"), Loc.T("Všechna nastavení; Esc vrátí předchozí pohled")),
                (Loc.T("Delete"), Loc.T("Ukončit vybraný proces; ve Spojení zavřít vybrané spojení")),
                (Loc.T("Enter"), Loc.T("Podrobnosti vybraného procesu; ve Spojení a v Historii přejít na proces")),
                (Loc.T("Ctrl+C"), Loc.T("Zkopírovat vybrané řádky")),
                (Loc.T("Ctrl+Shift+E"), Loc.T("Exportovat zobrazenou tabulku jako CSV")),
                ("← →", Loc.T("Sbalit nebo rozbalit skupinu či větev")),
                ("← → Home End", Loc.T("V grafu: kurzor po vzorcích; Enter připne čas, Shift+Enter vybere úsek, Esc výběr zruší")),
                (Loc.T("Shift+F10"), Loc.T("Nabídka vybraného řádku")),
                ("A … Z", Loc.T("Skočit v seznamu na řádek, který začíná psaným textem")),
                ("Alt+↑, Alt+↓", Loc.T("Posunout zařízení v seznamu Výkonu")),
                ("F5", Loc.T("Znovu načíst položky po spuštění a historii")),
                ("Esc", Loc.T("Zavřít okno podrobností nebo událostí, ukončit souhrnné zobrazení")),
                ("Alt", Loc.T("Ukáže písmena pro přepnutí pohledu a otevření nastavení")),
                ("F1", Loc.T("Tento přehled"))
            ];
            var grid = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < rows.Length; ++i) {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var keys = Label(rows[i].Keys, 12, 0xe9eef0); Grid.SetRow(keys, i); grid.Children.Add(keys);
                var text = Label(rows[i].Text, 12, 0x95a4ad); text.TextWrapping = TextWrapping.Wrap; Grid.SetRow(text, i); Grid.SetColumn(text, 1); grid.Children.Add(text);
            }
            AutomationProperties.SetAutomationId(grid, "shortcuts-list");
            // A low window shows a part of the list; the rest is reached by scrolling, also with the arrow keys.
            var scroll = new ScrollViewer { Content = grid, IsTabStop = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(120, root.ActualHeight - 200), Padding = new Thickness(0, 0, 14, 0) };
            AutomationProperties.SetName(scroll, Loc.T("Klávesové zkratky"));
            // Only one ContentDialog can be open; with another one on screen the overview simply does not show.
            try { await Appearance.Dialog(new ContentDialog { Title = Loc.T("Klávesové zkratky"), XamlRoot = root.XamlRoot, Content = scroll, CloseButtonText = Loc.T("Zavřít") }).ShowAsync(); }
            catch (System.Runtime.InteropServices.COMException) { }
        } finally { shortcutsOpen = false; }
    }

    private void ConfigureAppearance()
    {
        Appearance.Attach(this, root);
        appearance.FontSize = 11; appearance.Padding = new Thickness(4, 0, 4, 0);
        appearance.HorizontalAlignment = HorizontalAlignment.Stretch;
        appearance.VerticalAlignment = VerticalAlignment.Bottom; appearance.Margin = new Thickness(8, 0, 8, 12);
        AutomationProperties.SetName(appearance, Loc.T("Nastavení aplikace"));
        AutomationProperties.SetAutomationId(appearance, "appearance-choice");
        ToolTipService.SetToolTip(appearance, Loc.T("Nová úloha, zkratky, vzhled, jazyk a práva správce"));
        var menu = new MenuFlyout();
        var runTask = new MenuFlyoutItem { Text = Loc.T("Spustit novou úlohu…"), KeyboardAcceleratorTextOverride = Loc.T("Ctrl+N") };
        AutomationProperties.SetAutomationId(runTask, "run-task");
        runTask.Click += async (_, _) => await RunNewTaskAsync();
        menu.Items.Add(runTask);
        var onTop = new ToggleMenuFlyoutItem { Text = Loc.T("Vždy navrchu") };
        AutomationProperties.SetAutomationId(onTop, "always-on-top");
        onTop.Click += (_, _) => windowPresenter.IsAlwaysOnTop = onTop.IsChecked;
        menu.Items.Add(onTop);
        var minimize = new ToggleMenuFlyoutItem { Text = Loc.T("Minimalizovat při použití") };
        AutomationProperties.SetAutomationId(minimize, "minimize-on-use");
        ToolTipService.SetToolTip(minimize, Loc.T("Po příkazu Přepnout na se okno NKS minimalizuje, jako ve Správci úloh."));
        minimize.Click += (_, _) => minimizeOnUse = minimize.IsChecked;
        menu.Items.Add(minimize);
        ConfigureTray(menu);
        var startPages = new MenuFlyoutSubItem { Text = Loc.T("Výchozí stránka") };
        AutomationProperties.SetAutomationId(startPages, "start-page");
        var pages = new List<(DesktopView? Page, RadioMenuFlyoutItem Item)>();
        foreach (var page in NavigationOrder.Select(page => (DesktopView?)page).Prepend(null)) {
            var item = new RadioMenuFlyoutItem { Text = page is { } fixedPage ? AutomationProperties.GetName(NavButton(fixedPage)) : Loc.T("Naposledy otevřená"), GroupName = "start-page" };
            AutomationProperties.SetAutomationId(item, "start-page-" + (page is { } named ? LaunchArguments.ViewName(named) : "last"));
            item.Click += (_, _) => startPage = page;
            pages.Add((page, item)); startPages.Items.Add(item);
        }
        menu.Items.Add(startPages);
        var shortcuts = new MenuFlyoutItem { Text = Loc.T("Klávesové zkratky"), KeyboardAcceleratorTextOverride = "F1" };
        AutomationProperties.SetAutomationId(shortcuts, "shortcuts");
        shortcuts.Click += async (_, _) => await ShowShortcutsAsync();
        menu.Items.Add(shortcuts); menu.Items.Add(new MenuFlyoutSeparator());
        var choices = new Dictionary<AppAppearance, ToggleMenuFlyoutItem>();
        void UpdateChecks() { foreach (var (mode, choice) in choices) choice.IsChecked = mode == Appearance.Preference; }
        foreach (var (mode, label) in new[] { (AppAppearance.System, Loc.T("Podle Windows")), (AppAppearance.Light, Loc.T("Světlý")), (AppAppearance.Dark, Loc.T("Tmavý")) }) {
            var item = new ToggleMenuFlyoutItem { Text = label };
            AutomationProperties.SetAutomationId(item, "appearance-" + mode.ToString().ToLowerInvariant());
            item.Click += (_, _) => { SelectAppearance(mode); UpdateChecks(); };
            choices.Add(mode, item); menu.Items.Add(item);
        }
        var language = new MenuFlyoutSubItem { Text = Loc.T("Jazyk") };
        AutomationProperties.SetAutomationId(language, "language-choice");
        var languages = new Dictionary<string, ToggleMenuFlyoutItem>();
        foreach (var code in Loc.Languages.Prepend(Loc.SystemPreference)) {
            var item = new ToggleMenuFlyoutItem { Text = code == Loc.SystemPreference ? Loc.T("Podle Windows") : Loc.NativeName(code) };
            AutomationProperties.SetAutomationId(item, "language-" + code);
            item.Click += (_, _) => {
                SelectLanguage(code);
                foreach (var (other, choice) in languages) choice.IsChecked = other == Loc.Preference;
            };
            languages.Add(code, item); language.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(language);
        AddReplacementMenu(menu);
        AddElevationMenu(menu);
        var allSettings = new MenuFlyoutItem { Text = Loc.T("Všechna nastavení"), KeyboardAcceleratorTextOverride = Loc.T("Ctrl+,") };
        AutomationProperties.SetAutomationId(allSettings, "settings-open");
        allSettings.Click += (_, _) => ShowSettings();
        menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(allSettings);
        menu.Opening += (_, _) => {
            onTop.IsChecked = windowPresenter.IsAlwaysOnTop; minimize.IsChecked = minimizeOnUse; UpdateChecks();
            foreach (var (page, item) in pages) item.IsChecked = page == startPage;
            foreach (var (code, choice) in languages) choice.IsChecked = code == Loc.Preference;
        };
        // An item of the menu may have changed a value the open settings page shows; its handler has run by the time this is dequeued.
        menu.Closed += (_, _) => DispatcherQueue.TryEnqueue(() => RefreshSettings());
        appearanceMenu = menu; appearance.Flyout = menu; sidebar.Children.Add(appearance);
        // Registered before the keys of the settings page, so a combination being captured reaches no other shortcut.
        ConfigureHotkey();
        ConfigureSettings(); RegisterShellSettings();
    }

    /// <summary>Applies and stores the theme; the gear menu and the settings page both change it here.</summary>
    private void SelectAppearance(AppAppearance mode)
    {
        if (!Appearance.Select(mode)) Note(Loc.T("Vzhled je změněný, ale volbu se nepodařilo uložit pro příští spuštění."));
    }

    /// <summary>Stores the language for the next start; the gear menu and the settings page both change it here.</summary>
    private void SelectLanguage(string code) => Note(Loc.Select(code) ? Loc.T("Jazyk se změní po restartu aplikace.") : Loc.T("Jazyk se nepodařilo uložit."));

    /// <summary>
    /// Registers the settings the gear menu also offers. Every row reads and writes the state the menu uses, so the two cannot disagree.
    /// </summary>
    private void RegisterShellSettings()
    {
        (AppAppearance Mode, string Id, string Label)[] themes = [(AppAppearance.System, "system", Loc.T("Podle Windows")),
            (AppAppearance.Light, "light", Loc.T("Světlý")), (AppAppearance.Dark, "dark", Loc.T("Tmavý"))];
        settings.Add(new ChoiceSetting("theme", SettingSection.Appearance, Loc.T("Motiv"), Loc.T("Světlé nebo tmavé barvy aplikace."),
            [.. themes.Select(theme => new SettingOption(theme.Id, theme.Label))], () => themes.First(theme => theme.Mode == Appearance.Preference).Id,
            id => SelectAppearance(themes.First(theme => theme.Id == id).Mode), "system"));
        settings.Add(new ChoiceSetting("language", SettingSection.Appearance, Loc.T("Jazyk"), Loc.T("Změna se projeví po restartu aplikace."),
            [new(Loc.SystemPreference, Loc.T("Podle Windows")), .. Loc.Languages.Select(code => new SettingOption(code, Loc.NativeName(code)))],
            () => Loc.Preference, code => SelectLanguage(code), Loc.SystemPreference));
        settings.Add(new ToggleSetting("always-on-top", SettingSection.Window, Loc.T("Vždy navrchu"), Loc.T("Okno zůstane nad ostatními okny."),
            () => windowPresenter.IsAlwaysOnTop, on => windowPresenter.IsAlwaysOnTop = on));
        settings.Add(new ToggleSetting("minimize-on-use", SettingSection.Window, Loc.T("Minimalizovat při použití"),
            Loc.T("Po příkazu Přepnout na se okno NKS minimalizuje, jako ve Správci úloh."), () => minimizeOnUse, on => minimizeOnUse = on));
        settings.Add(new ToggleSetting("tray", SettingSection.Window, Loc.T("Při minimalizaci skrýt do oznamovací oblasti"),
            Loc.T("Minimalizované okno zmizí z hlavního panelu, zůstane ikona u hodin."), () => trayEnabled, on => SetTrayEnabled(on)));
        settings.Add(new ToggleSetting("close-to-tray", SettingSection.Window, Loc.T("Zavřít do oznamovací oblasti"),
            Loc.T("Zavírací tlačítko okno jen skryje, program běží dál s ikonou u hodin."), () => closeToTray, on => { SetCloseToTray(on); SaveSession(); }) {
            AutomationId = "setting-close-to-tray", Tip = Loc.T("Program ukončíte z nabídky ikony. Když ikonu nejde zobrazit, zavírací tlačítko ho ukončí.")
        });
        RegisterAutostartSetting();
        settings.Add(new ChoiceSetting("start-page", SettingSection.Window, Loc.T("Výchozí stránka"), Loc.T("Pohled, který se otevře po spuštění."),
            [new("last", Loc.T("Naposledy otevřená")), .. NavigationOrder.Select(page => new SettingOption(LaunchArguments.ViewName(page), AutomationProperties.GetName(NavButton(page))))],
            () => startPage is { } page ? LaunchArguments.ViewName(page) : "last", id => startPage = LaunchArguments.ViewFromName(id), "last"));
        settings.Add(new ToggleSetting("process-name", SettingSection.Processes, Loc.T("Název jako popis a soubor"),
            Loc.T("V seznamu procesů je popis programu a za ním název souboru."), () => ProcessNames.Mode == ProcessNameMode.Description,
            on => ProcessNames.Mode = on ? ProcessNameMode.Description : ProcessNameMode.File, true));
        settings.Add(new ToggleSetting("process-panel", SettingSection.Processes, ProcessPanel.Title, ProcessPanel.Description,
            () => ProcessPanel.Enabled, on => ProcessPanel.Enabled = on));
        RegisterLeakSettings();
        RegisterUnitSettings();
        RegisterRuleSettings();
        RegisterDiskHealthSettings();
        RegisterThresholdSettings();
        RegisterHistorySettings();
        settings.Add(new ToggleSetting("always-elevated", SettingSection.Rights, Loc.T("Spouštět vždy jako správce"),
            Loc.T("Windows se při každém spuštění zeptá na práva správce."), () => ElevationPreference.Always, on => SetAlwaysElevated(on)) { Tip = AlwaysElevatedHint });
        settings.Add(new ButtonSetting("replace-task-manager", SettingSection.Rights, Loc.T("Nahradit Správce úloh Windows"),
            Loc.T("Ctrl+Shift+Esc otevře NKS místo Správce úloh Windows."), Loc.T("Změnit…"), () => _ = ChangeReplacementAsync()) {
            Tip = Loc.T("Ctrl+Shift+Esc, Ctrl+Alt+Del → Správce úloh, hlavní panel, Win+X a Win+R taskmgr pak otevřou NKS Task Manager."),
            Opened = () => _ = RefreshReplacementSettingAsync()
        });
        RegisterMcpSettings();
        settings.Add(new ButtonSetting("shortcuts", SettingSection.Keyboard, Loc.T("Klávesové zkratky"), Loc.T("Přehled otevře i klávesa F1."),
            Loc.T("Zobrazit"), () => _ = ShowShortcutsAsync()));
        RegisterHotkeySetting();
        RegisterTransferSettings();
        RegisterReportSettings();
    }
}
