using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Rules for processes in the main window: their section of the settings page, the editor and the wiring of the engine.</summary>
public sealed partial class MainWindow
{
    private sealed class RuleLineView(ProcessRule rule, AutomationRegion line, TextBlock counts, ToggleSwitch enabled, Button apply, Button remove)
    {
        internal ProcessRule Rule { get; set; } = rule;
        internal AutomationRegion Line => line;
        internal TextBlock Counts => counts;
        internal ToggleSwitch Enabled => enabled;
        internal Button Apply => apply;
        internal Button Remove => remove;
    }

    private const string RuleRow = "rules";
    private static readonly SettingSection RuleSection = new("rules", Loc.T("Pravidla"));
    // An elevated copy beside programs with standard rights changes on its own only what a standard copy could.
    private static readonly Lazy<bool> ruleRestricted = new(() => RunningElevated && !ProcessFacts.HasUndividedToken());
    private readonly ProcessActionsClient ruleActionsClient = new();
    private readonly List<RuleLineView> ruleLines = [];
    private ProcessRuleStore? ruleStore;
    private ProcessRuleEngine? ruleEngine;
    private StackPanel? ruleLinesHost;
    private TextBlock? ruleNote;
    private Button? ruleAdd;
    private bool rulesClosed, ruleSwitching;

    private static string RuleUnsaved => Loc.T("Pravidla se nepodařilo uložit.");

    /// <summary>
    /// Adds the Pravidla section and starts the engine. The helper client is the engine's own, so a rule at work never makes
    /// the user's own action wait. A QA or diagnostic launch reads and writes no rules file, as it leaves the session alone.
    /// </summary>
    private void RegisterRuleSettings()
    {
        string file = Path.Combine(SessionState.Folder, ProcessRules.FileName);
        bool stored = SessionState.Enabled;
        var own = new Lazy<IReadOnlySet<string>>(() => ProcessRules.ReadOwnNames());
        var store = new ProcessRuleStore(() => stored ? ProcessRuleStore.ReadFile(file) : new([], false), text => !stored || SettingsFile.Write(file, text), () => own.Value,
            () => (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var engine = new ProcessRuleEngine(new RuleHost(
            (request, cancellation) => ExecuteRuleRequestAsync(request, cancellation),
            key => { string? path = ProcessIcons.ImagePath(key, out bool gone); return (path, gone); },
            (key, path, cancellation) => ReadRulePublisherAsync(key, path, cancellation),
            // Medium is the integrity level of programs with standard rights; a level that cannot be read is treated as higher.
            key => ruleRestricted.Value && ProcessFacts.ReadIntegrity(key) is not (>= 0 and <= 0x2000),
            () => own.Value, () => Environment.TickCount64, () => (ulong)DateTime.UtcNow.ToFileTimeUtc()), (uint)Environment.ProcessId);
        ruleStore = store; ruleEngine = engine;
        // The engine and the file read report from other threads, which must not ask the window for its queue.
        var queue = DispatcherQueue;
        store.Changed += () => { engine.SetRules(store.Rules); ShowRuleLines(); };
        // Counts change while the page is closed as well; it shows them when it opens.
        engine.Changed += () => queue.TryEnqueue(() => { if (settingsOpen) ShowRuleCounts(); });
        string title = Loc.T("Pravidla pro procesy");
        // The sentence names the setting that keeps the application running, when the page has it.
        string sentence = settings.Rows.FirstOrDefault(row => row.Key == "autostart") is { } startRow
            ? Loc.F("Pravidla platí, jen když aplikace běží, proto zapněte i „{0}“.", startRow.Title) : Loc.T("Pravidla platí, jen když aplikace běží.");
        settings.Add(new CustomSetting(RuleRow, RuleSection, title, sentence, () => {
            var add = Button(Loc.T("Přidat pravidlo…"));
            add.Click += (_, _) => EditProcessRule("", "");
            return ruleAdd = add;
        }, () => {
            // The row names its control by the title alone, which would hide what the button does from a screen reader.
            if (ruleAdd is { } add) AutomationProperties.SetName(add, title + ": " + Loc.T("Přidat pravidlo…"));
        }) {
            AutomationId = "rule-add", Below = () => BuildRuleList(), Opened = () => ShowRuleCounts(),
            Tip = Loc.T("Pravidlo se použije jednou na každý proces programu spuštěný po vytvoření nebo zapnutí pravidla. Na procesy, které běžely už předtím, ho použije tlačítko Použít teď.")
        });
        // The file and the names of the application's own programs are read off the UI thread. No process is looked at before
        // that, so the rules see every running process for the first time.
        if (stored)
            _ = Task.Run(() => { _ = own.Value; return ProcessRuleStore.ReadFile(file); }).ContinueWith(task => queue.TryEnqueue(() => {
                if (!rulesClosed) store.Load(task.IsCompletedSuccessfully ? task.Result : new([], true));
            }), TaskScheduler.Default);
        else store.Load(new([], false));
        Closed += (_, _) => { rulesClosed = true; engine.Dispose(); ruleActionsClient.Dispose(); };
    }

    /// <summary>Runs on every tick; the engine looks at the process list only when a new process frame arrived.</summary>
    private void FollowProcessRules()
    {
        if (ruleStore is { Loaded: true } && ruleEngine is { } engine) engine.Observe(model);
    }

    /// <summary>
    /// Sends one request of the engine. The client takes one request at a time and stays busy for a moment after a request
    /// that ran into its limit, until its helper is gone; the next request waits for that instead of failing with it.
    /// </summary>
    private async Task<ProcessActionsBatch> ExecuteRuleRequestAsync(ProcessActionsRequest request, CancellationToken cancellation)
    {
        for (int wait = 0; wait < 20 && ruleActionsClient.IsBusy; ++wait) await Task.Delay(50, cancellation).ConfigureAwait(false);
        return await ruleActionsClient.ExecuteAsync(request, cancellation).ConfigureAwait(false);
    }

    private async Task<RulePublisher> ReadRulePublisherAsync(ProcessKey key, string path, CancellationToken cancellation)
    {
        try {
            var result = await processDetailsClient.ReadFileSignatureAsync(key.Boot, path, cancellation).ConfigureAwait(false);
            if (result.State == ProcessDetailsState.Ok && result.Signature is { } signature)
                return signature.State switch {
                    ModuleSignatureState.Valid => new(RulePublisherState.Verified, signature.Publisher),
                    ModuleSignatureState.Unsigned or ModuleSignatureState.Untrusted => new(RulePublisherState.None, ""),
                    _ => new(RulePublisherState.Unverifiable, "")
                };
        } catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or ArgumentException or ObjectDisposedException) { }
        return new(RulePublisherState.Unverifiable, "");
    }

    /// <summary>Builds the list under the row. The page builds its rows again when a setting is added, so the list is new each time.</summary>
    private FrameworkElement BuildRuleList()
    {
        var list = new AutomationRegion(AutomationControlType.Group);
        AutomationProperties.SetAutomationId(list, "settings-rules"); AutomationProperties.SetName(list, Loc.T("Pravidla pro procesy"));
        list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var lines = new StackPanel();
        var note = HardwareFactRows.Text("", 0x95a4ad, 11);
        AutomationProperties.SetAutomationId(note, "rules-note");
        Grid.SetRow(note, 1); list.Children.Add(lines); list.Children.Add(note);
        ruleLinesHost = lines; ruleNote = note; ruleLines.Clear();
        ShowRuleLines();
        return list;
    }

    /// <summary>
    /// Shows the rules of the store. Lines are built again only when a rule was added or removed; a switched rule keeps its
    /// line, so the focus stays on the switch.
    /// </summary>
    private void ShowRuleLines()
    {
        if (ruleStore is not { } store || ruleLinesHost is not { } host || ruleNote is not { } note) return;
        var rules = store.Rules;
        bool same = ruleLines.Count == rules.Count;
        for (int i = 0; same && i < rules.Count; ++i) same = ruleLines[i].Rule.Id == rules[i].Id;
        if (!same) {
            host.Children.Clear(); ruleLines.Clear();
            foreach (var rule in rules) {
                var line = BuildRuleLine(rule);
                ruleLines.Add(line); host.Children.Add(line.Line);
            }
        }
        ruleSwitching = true;
        try {
            for (int i = 0; i < rules.Count; ++i) {
                var line = ruleLines[i]; line.Rule = rules[i];
                if (line.Enabled.IsOn != rules[i].Enabled) line.Enabled.IsOn = rules[i].Enabled;
                SetEnabled(line.Apply, rules[i].Enabled);
            }
        } finally { ruleSwitching = false; }
        string text = store.Unreadable ? Loc.T("Soubor pravidel nejde přečíst, proto se pravidla nenačetla a nová se neuloží.")
            : store.Skipped > 0 ? Loc.F("Poškozené řádky souboru pravidel, které se nenačetly: {0}", store.Skipped)
            : rules.Count == 0 && store.Loaded ? Loc.T("Zatím žádné pravidlo.") : "";
        if (note.Text != text) note.Text = text;
        SetVisible(note, text.Length > 0);
        ShowRuleCounts();
    }

    /// <summary>Shows the counts of every rule; a text is touched only when it changed.</summary>
    private void ShowRuleCounts()
    {
        if (rulesClosed || ruleEngine is not { } engine) return;
        foreach (var line in ruleLines) {
            string text = ProcessRules.CountsText(engine.Counts(line.Rule.Id));
            if (line.Counts.Text == text) continue;
            line.Counts.Text = text;
            AutomationProperties.SetName(line.Line, ProcessRules.ConditionText(line.Rule) + ". " + ProcessRules.ActionText(line.Rule) + ". " + text);
        }
    }

    private RuleLineView BuildRuleLine(ProcessRule rule)
    {
        var line = new AutomationRegion(AutomationControlType.Group) { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4) };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 3; ++i) line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var condition = new TextBlock { FontFamily = UiTypography.Font, FontSize = 12, Foreground = Display.Brush(0xe9eef0), TextTrimming = TextTrimming.CharacterEllipsis };
        condition.Inlines.Add(new Run { Text = rule.Name });
        if (rule.Path.Length > 0) { condition.Inlines.Add(new Run { Text = " · " }); condition.Inlines.Add(new Run { Text = rule.Path, FontFamily = UiTypography.Mono }); }
        if (rule.Publisher.Length > 0) condition.Inlines.Add(new Run { Text = " · " + Loc.F("vydavatel {0}", rule.Publisher) });
        ToolTipService.SetToolTip(condition, ProcessRules.ConditionText(rule));
        var action = HardwareFactRows.Text(ProcessRules.ActionText(rule), 0x95a4ad, 11);
        var counts = HardwareFactRows.Text("", 0x95a4ad, 11);
        ToolTipService.SetToolTip(counts, Loc.T("Počty od spuštění aplikace."));
        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        // The line carries the three texts as its name, so they stay out of the automation tree.
        foreach (var text in new[] { condition, action, counts }) { AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw); texts.Children.Add(text); }
        line.Children.Add(texts);

        var apply = Button(Loc.T("Použít teď"));
        apply.Height = 26; apply.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(apply, "rule-apply-now"); AutomationProperties.SetName(apply, Loc.F("Použít teď: {0}", rule.Name));
        ToolTipService.SetToolTip(apply, Loc.T("Použije pravidlo na procesy programu, které už běží."));
        var enabled = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 40, VerticalAlignment = VerticalAlignment.Center, IsOn = rule.Enabled };
        AutomationProperties.SetAutomationId(enabled, "rule-enabled"); AutomationProperties.SetName(enabled, Loc.F("Pravidlo zapnuto: {0}", rule.Name));
        var remove = new Button {
            Content = new Viewbox { Width = 13, Height = 13, Stretch = Stretch.Uniform, Child = new SymbolIcon(Symbol.Delete) },
            Width = 28, Height = 26, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = Display.Brush(0x95a4ad), VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(remove, "rule-remove"); AutomationProperties.SetName(remove, Loc.F("Odebrat pravidlo: {0}", rule.Name));
        ToolTipService.SetToolTip(remove, Loc.T("Odebrat pravidlo"));
        Grid.SetColumn(apply, 1); Grid.SetColumn(enabled, 2); Grid.SetColumn(remove, 3);
        line.Children.Add(apply); line.Children.Add(enabled); line.Children.Add(remove);

        var view = new RuleLineView(rule, line, counts, enabled, apply, remove);
        apply.Click += (_, _) => ApplyRuleNow(view.Rule);
        enabled.Toggled += (_, _) => {
            // The comparison also stops the event raised when the switch is put back.
            if (ruleSwitching || ruleStore is not { } store || enabled.IsOn == view.Rule.Enabled) return;
            if (store.SetEnabled(view.Rule.Id, enabled.IsOn)) return;
            Note(RuleUnsaved);
            ruleSwitching = true;
            try { enabled.IsOn = view.Rule.Enabled; } finally { ruleSwitching = false; }
        };
        remove.Click += (_, _) => {
            if (ruleStore is not { } store) return;
            int at = ruleLines.IndexOf(view);
            if (!store.Remove(view.Rule.Id)) { Note(RuleUnsaved); return; }
            // The line is gone; once the new lines are laid out the focus goes to the rule that took its place, or to the button that adds one.
            DispatcherQueue.TryEnqueue(() => {
                if (rulesClosed) return;
                if (at >= 0 && ruleLines.Count > 0) ruleLines[Math.Min(at, ruleLines.Count - 1)].Remove.Focus(FocusState.Programmatic);
                else ruleAdd?.Focus(FocusState.Programmatic);
            });
        };
        return view;
    }

    private void ApplyRuleNow(ProcessRule rule)
    {
        if (ruleEngine is not { } engine) return;
        var running = model.Processes.Where(row => !row.Ended).Select(row => new ProcessSeen(row.Key, row.ParentPid, row.Name, row.Created100ns)).ToArray();
        int queued = engine.ApplyNow(rule.Id, running);
        Note(queued == 0 ? Loc.T("Program z pravidla teď neběží.") : Loc.F("Pravidlo se používá na běžící procesy: {0}", queued));
    }

    /// <summary>True for a row a rule can be made from: a living process that is neither the system nor this application.</summary>
    private bool RuleSource(ProcessRow row) => ruleStore is not null && model.IsCurrent(row) && row.Name.Length > 0 && row.Key.Pid is not (0 or 4)
        && row.Key.Pid != Environment.ProcessId;

    /// <summary>
    /// Opens the editor for the program of a process row. The path is the image path Windows resolves for the process, the
    /// same one a rule is later compared with; a row whose path cannot be read gives a rule by name alone.
    /// </summary>
    private void CreateRuleFor(ProcessRow row)
    {
        string? path;
        try { path = ProcessIcons.ImagePath(row.Key); }
        catch (NativeMonitorException) { path = null; }
        EditProcessRule(row.Name, path ?? "");
    }

    private static string RuleProblemText(RuleProblem problem) => problem switch {
        RuleProblem.Name => Loc.T("Zadejte název souboru programu, například program.exe."),
        RuleProblem.Path => Loc.T("Cesta musí být celá cesta k souboru, který se jmenuje jako program."),
        RuleProblem.Publisher => Loc.T("Vydavatel je příliš dlouhý nebo obsahuje nepovolené znaky."),
        RuleProblem.Priority => Loc.T("Tuto prioritu pravidlo nastavit nemůže."),
        RuleProblem.Processors => Loc.T("Procesory zapište čísly 0 až 63, například 0-3,6."),
        RuleProblem.NoAction => Loc.T("Vyberte, co má pravidlo nastavit."),
        RuleProblem.Own => Loc.T("Pravidlo nejde vytvořit pro NKS Task Manager ani jeho pomocné procesy."),
        RuleProblem.Duplicate => Loc.T("Pravidlo se stejnou podmínkou už existuje."),
        RuleProblem.Full => Loc.F("Pravidel může být nejvýše {0}.", ProcessRules.MaximumRules),
        _ => RuleUnsaved
    };

    /// <summary>
    /// Asks for a new rule in a dialog; the process menu passes the name and the image path of its row. Only one
    /// ContentDialog can be open, so it waits behind the flags of the other dialogs and holds the one of the shortcut
    /// overview while it is open. The rule is saved when the dialog is confirmed; what keeps it from being saved is said
    /// in the dialog, which then stays open.
    /// </summary>
    private async void EditProcessRule(string name, string path)
    {
        if (ruleStore is not { } store || rulesClosed || shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy) return;
        shortcutsOpen = true;
        try {
            static TextBox Field(string header, string text, string id, string placeholder, int limit)
            {
                // Two more than the stored text may have, for a path pasted in quotes.
                var box = new TextBox { Header = header, Text = text, PlaceholderText = placeholder, MaxLength = limit + 2, FontFamily = UiTypography.Font, FontSize = 12 };
                AutomationProperties.SetAutomationId(box, id); AutomationProperties.SetName(box, header);
                return box;
            }
            static ComboBox Pick(string header, string id, params string[] items)
            {
                var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, FontFamily = UiTypography.Font, FontSize = 12 };
                foreach (string item in items) box.Items.Add(new ComboBoxItem { Content = item });
                box.SelectedIndex = 0;
                AutomationProperties.SetAutomationId(box, id); AutomationProperties.SetName(box, header);
                return box;
            }
            var program = Field(Loc.T("Program"), name, "rule-name", Loc.T("například program.exe"), ProcessRules.MaximumName);
            var location = Field(Loc.T("Celá cesta k souboru (nepovinné)"), path, "rule-path", "", ProcessRules.MaximumPath);
            location.FontFamily = UiTypography.Mono;
            var publisher = Field(Loc.T("Vydavatel podpisu (nepovinné)"), "", "rule-publisher", "", ProcessRules.MaximumPublisher);
            var priority = Pick(Loc.T("Priorita"), "rule-priority", [Loc.T("Neměnit"), .. ProcessRules.Priorities.Select(known => ProcessRules.PriorityText(known.Value))]);
            var efficiency = Pick(Loc.T("Režim efektivity"), "rule-efficiency", Loc.T("Neměnit"), Loc.T("Zapnout"), Loc.T("Vypnout"));
            ToolTipService.SetToolTip(efficiency, Loc.T("Režim efektivity nastaví i nízkou prioritu; priorita zvolená v pravidle se nastaví po něm."));
            var affinity = Field(Loc.T("Spřažení: procesory (nepovinné)"), "", "rule-affinity", Loc.T("například 0-3,6"), 200);
            var sets = Field(Loc.T("CPU sets: procesory (nepovinné)"), "", "rule-cpu-sets", Loc.T("například 0-3 nebo 1:0-7 pro skupinu 1"), 400);
            var failure = ServiceActionText("", 0xe9eef0); failure.Visibility = Visibility.Collapsed;
            bool saved = false;
            var body = new StackPanel { Spacing = 8, MinWidth = 380 };
            foreach (FrameworkElement part in new FrameworkElement[] { program, location, publisher, priority, efficiency, affinity, sets, failure }) body.Children.Add(part);
            var dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Pravidlo pro program"), XamlRoot = root.XamlRoot, PrimaryButtonText = Loc.T("Uložit"), CloseButtonText = Loc.T("Zrušit"),
                DefaultButton = ContentDialogButton.Primary,
                Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    MaxHeight = Math.Max(120, root.ActualHeight - 240), Padding = new Thickness(0, 0, 14, 0) }
            });
            dialog.PrimaryButtonClick += (_, click) => {
                var cpus = ProcessRules.ParseProcessors(affinity.Text, false); var groups = ProcessRules.ParseProcessors(sets.Text, true);
                var problem = RuleProblem.Processors;
                if (cpus is not null && groups is not null) {
                    uint value = priority.SelectedIndex > 0 ? ProcessRules.Priorities[priority.SelectedIndex - 1].Value : 0;
                    var mode = efficiency.SelectedIndex switch { 1 => RuleEfficiency.On, 2 => RuleEfficiency.Off, _ => RuleEfficiency.Keep };
                    var rule = ProcessRules.Normalize(new(0, true, program.Text, location.Text, publisher.Text, value, mode, cpus.Length > 0 ? cpus[0].Mask : 0, groups), true, out problem);
                    if (rule is not null) problem = store.Add(rule);
                }
                if (problem == RuleProblem.None) { saved = true; return; }
                failure.Text = RuleProblemText(problem); failure.Visibility = Visibility.Visible;
                Announce(failure, AutomationLiveSetting.Assertive);
                click.Cancel = true;
            };
            dialog.Opened += (_, _) => { if (name.Length == 0) program.Focus(FocusState.Programmatic); else priority.Focus(FocusState.Programmatic); };
            await dialog.ShowAsync();
            // The dialog may have been opened from the process list, where the new rule is not on screen.
            if (saved && !rulesClosed) Note(Loc.T("Pravidlo je uložené. Na procesy, které už běží, ho použije Použít teď v Nastavení."));
        } catch (Exception) {
            // Another dialog was already open, or the window is closing.
            if (!rulesClosed) Note(Loc.T("Pravidlo teď nelze vytvořit."));
        } finally { shortcutsOpen = false; }
    }
}
