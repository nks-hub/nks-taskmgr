using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly Button processActionsButton = Button(Loc.T("Akce"));
    private readonly ProcessActionsClient processActionsClient = new();
    private readonly ElevationBrokerClient elevationBrokerClient = new();
    private CancellationTokenSource? processActionOperation;
    private ProcessRow[] processActionTargets = [];
    private ContentDialog? processActionDialog;
    private Func<bool>? processActionInputReady;
    private bool processActionBusy, processActionsClosed, processActionDispatched;

    private void ConfigureProcessActions()
    {
        processActionsButton.Height = 29; processActionsButton.IsEnabled = false;
        AutomationProperties.SetName(processActionsButton, Loc.T("Akce s vybranými živými procesy"));
        AutomationProperties.SetAutomationId(processActionsButton, "process-actions");
        var menu = new MenuFlyout();
        foreach (var command in MenuActions) {
            var item = new MenuFlyoutItem { Text = ActionTitle(command) + "…" };
            item.Click += async (_, _) => await StartProcessActionAsync(command); menu.Items.Add(item);
        }
        processActionsButton.Flyout = menu;
        var administrator = new MenuFlyoutSubItem { Text = Loc.T("Se zvýšenými právy správce") };
        foreach (var command in MenuActions) {
            var item = new MenuFlyoutItem { Text = Loc.F("{0} jako správce…", ActionTitle(command)) };
            item.Click += async (_, _) => await StartProcessActionAsync(command, elevated: true); administrator.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(administrator);
        Closed += (_, _) => {
            processActionsClosed = true; processActionOperation?.Cancel(); processActionDialog?.Hide(); processActionsClient.Dispose(); elevationBrokerClient.Dispose();
        };
    }

    /// <summary>The process commands of the Akce button and the row menu, in menu order.</summary>
    private static readonly ProcessActionCommand[] MenuActions = [ProcessActionCommand.CloseWindows, ProcessActionCommand.Terminate, ProcessActionCommand.TerminateTree,
        ProcessActionCommand.Suspend, ProcessActionCommand.Resume, ProcessActionCommand.Priority, ProcessActionCommand.Efficiency, ProcessActionCommand.IoPriority, ProcessActionCommand.MemoryPriority, ProcessActionCommand.Affinity, ProcessActionCommand.CpuSets];

    private ProcessRow[] ActionSelection() => processList.SelectedItems.OfType<ProcessSlot>().Select(slot => slot.Row).ToArray();
    private bool Actionable(ProcessRow row) => model.IsCurrent(row) && !row.Stale && !row.Key.Boot.IsEmpty
        && row.Key.Kind is GenerationKind.CreationTime or GenerationKind.SequenceNumber
        && row.Key.Generation != 0 && row.Created100ns != 0 && row.Key.Pid is not (0 or 4) && row.Key.Pid != Environment.ProcessId;
    private bool ActionSelectionUnchanged(ProcessRow[] rows)
    {
        var selected = ActionSelection();
        return rows.Length == selected.Length && rows.All(row => Actionable(row) && selected.Contains(row));
    }

    private void RefreshProcessActions()
    {
        var rows = ActionSelection();
        SetEnabled(processActionsButton, !processActionBusy && !processActionsClient.IsBusy && !elevationBrokerClient.IsBusy && rows.Length is > 0 and <= 64 && rows.All(Actionable));
        SetToolTip(processActionsButton, processActionsClient.IsBusy || elevationBrokerClient.IsBusy ? Loc.T("Čekám na ukončení vlastního pracovníka nebo požadavku se zvýšenými právy. Neopakujte akci.") : rows.Length > 64 ? Loc.T("Vyberte nejvýše 64 procesů.")
            : Loc.T("Zavření oken, ukončení, pozastavení, priorita a spřažení živých procesů stejného uživatele a relace"));
        if (!processActionBusy) return;
        bool current = ActionSelectionUnchanged(processActionTargets);
        if (!current && !processActionDispatched) processActionOperation?.Cancel();
        if (processActionInputReady is { } ready && processActionDialog is { } dialog)
            dialog.IsPrimaryButtonEnabled = current && ready();
    }

    private async Task StartProcessActionAsync(ProcessActionCommand command, bool elevated = false)
    {
        // A setting that could not even be read without elevation is offered once more through the elevation broker.
        if (await RunProcessActionAsync(command, elevated) && !processActionsClosed) await RunProcessActionAsync(command, true);
    }

    /// <summary>Runs one process command; true when the user asked to repeat it with administrator rights.</summary>
    private async Task<bool> RunProcessActionAsync(ProcessActionCommand command, bool elevated)
    {
        if (processActionBusy || processActionsClosed) return false;
        var rows = ActionSelection();
        if (rows.Length is < 1 or > 64 || !rows.All(Actionable)) return false;
        processActionBusy = true; processActionTargets = rows;
        using var operation = new CancellationTokenSource(); processActionOperation = operation; RefreshProcessActions();
        try {
            if (command == ProcessActionCommand.TerminateTree && rows.Length != 1) {
                await ActionMessageAsync(Loc.T("Ukončit strom procesů"), rows, Loc.T("Vyberte jeden živý kořen. Potomky znovu zjistí a ověří pracovník.")); return false;
            }
            if (command is ProcessActionCommand.Affinity or ProcessActionCommand.CpuSets && rows.Length != 1) {
                await ActionMessageAsync(ActionTitle(command), rows, Loc.T("Vyberte jeden proces. Každý proces má vlastní přiřazení procesorů.")); return false;
            }
            ProcessActionsBatch? query = null;
            if (command is ProcessActionCommand.Priority or ProcessActionCommand.Affinity or ProcessActionCommand.CpuSets or ProcessActionCommand.Efficiency
                or ProcessActionCommand.IoPriority or ProcessActionCommand.MemoryPriority) {
                bool cpuSets = command == ProcessActionCommand.CpuSets;
                footer.Text = cpuSets ? Loc.T("Načítám výchozí CPU sets a dostupné logické procesory…") : Loc.T("Načítám současnou prioritu a spřažení vybraných procesů…");
                query = await ExecuteActionRequestAsync(ActionRequest(cpuSets ? ProcessActionCommand.QueryCpuSets : ProcessActionCommand.Query, rows), elevated, operation.Token);
                if (query.Frame != (cpuSets ? ProcessActionFrame.CpuSets : ProcessActionFrame.Results)
                    || query.Results.Any(row => row.Outcome != ProcessActionOutcome.Inspected) || cpuSets && query.CpuSets?.Valid != true) {
                    bool refused = !elevated && !RunningElevated && query.Frame == ProcessActionFrame.Results
                        && query.Results.Any(item => item.Reason is ProcessActionReason.OwnerMismatch or ProcessActionReason.AccessDenied);
                    return await ActionResultsAsync(Loc.T("Nastavení procesu není dostupné"), rows, query, refused);
                }
            }
            if (!ActionSelectionUnchanged(rows) || operation.IsCancellationRequested) return false;
            var request = await ConfirmProcessActionAsync(command, rows, query);
            if (request is null || processActionsClosed) return false;
            if (!ActionSelectionUnchanged(rows) || operation.IsCancellationRequested) {
                await ActionMessageAsync(Loc.T("Výběr se změnil"), rows, Loc.T("Akce nebyla odeslána. Vyberte znovu živý proces.")); return false;
            }
            await ExecuteProcessActionAsync(request, rows, operation, elevated);
        } catch (System.Runtime.InteropServices.COMException) {
            // Another dialog opened during the query or the action; a further dialog would fail the same way.
            if (!processActionsClosed) Note(processActionDispatched ? Loc.T("Akce byla odeslána, ale výsledek nejde zobrazit, protože je otevřený jiný dialog.")
                : Loc.T("Akci nelze zobrazit, je otevřený jiný dialog. Nic nebylo odesláno."));
        } catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or OperationCanceledException) {
            if (!processActionsClosed) await ActionMessageAsync(Loc.T("Dotaz na nastavení nebyl dokončen"), rows,
                error is OperationCanceledException ? Loc.T("Výběr už není aktuální nebo byl dotaz zrušen. Změna nebyla odeslána.") : Loc.F("{0} Změna nebyla odeslána.", error.Message));
        } finally {
            processActionOperation = null; processActionTargets = []; processActionDialog = null; processActionInputReady = null;
            processActionBusy = processActionDispatched = false; if (!processActionsClosed) RefreshProcessActions();
        }
        return false;
    }

    private static ProcessActionsRequest ActionRequest(ProcessActionCommand command, ProcessRow[] rows, ulong argument = 0, uint group = 0)
        => new(command, rows.Select(row => new ProcessActionTarget(row.Key, row.Created100ns)).ToArray(), argument, group);

    private async Task<ProcessActionsRequest?> ConfirmProcessActionAsync(ProcessActionCommand command, ProcessRow[] rows, ProcessActionsBatch? query)
    {
        if (command == ProcessActionCommand.CpuSets) return await ConfirmCpuSetsAsync(rows, query!.CpuSets!);
        var content = new StackPanel { Spacing = 10, MinWidth = 280 };
        content.Children.Add(ActionText(ActionExplanation(command)));
        foreach (var row in rows) content.Children.Add(ActionText(ActionTargetName(row), 0xe9eef0));
        ulong argument = 0; uint group = 0; bool valid = true;
        ComboBox? priority = null;
        var processors = new List<(CheckBox Choice, ulong Mask)>();
        if (command == ProcessActionCommand.Priority) {
            priority = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            foreach (var option in new[] { new ActionPriority(0x40, Loc.T("Nízká")), new ActionPriority(0x4000, Loc.T("Podprůměrná")),
                new ActionPriority(0x20, Loc.T("Normální")), new ActionPriority(0x8000, Loc.T("Nadprůměrná")), new ActionPriority(0x80, Loc.T("Vysoká")) }) priority.Items.Add(option);
            foreach (var result in query!.Results) {
                var name = rows.First(row => row.Key == result.Target.Key);
                content.Children.Add(ActionText(Loc.F("{0}: současná priorita {1}", ActionTargetName(name), result.Flags.HasFlag(ProcessActionFlags.PriorityAvailable)
                    ? PriorityName(result.PriorityClass) : Loc.T("nedostupná") + WindowsError(result.PriorityError))));
            }
            uint current = query.Results.All(row => row.Flags.HasFlag(ProcessActionFlags.PriorityAvailable) && row.PriorityClass == query.Results[0].PriorityClass)
                ? query.Results[0].PriorityClass : 0;
            priority.SelectedItem = priority.Items.OfType<ActionPriority>().FirstOrDefault(option => option.Value == current);
            AutomationProperties.SetName(priority, Loc.T("Nová priorita procesu")); content.Children.Add(priority);
            content.Children.Add(ActionText(Loc.T("Vysoká priorita může omezit odezvu ostatních aplikací.")));
        } else if (command == ProcessActionCommand.Efficiency) {
            priority = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            var on = new ActionPriority(1, Loc.T("Zapnout")); var off = new ActionPriority(0, Loc.T("Vypnout"));
            priority.Items.Add(on); priority.Items.Add(off);
            foreach (var result in query!.Results) {
                var name = rows.First(row => row.Key == result.Target.Key);
                content.Children.Add(ActionText(Loc.F("{0}: režim efektivity {1}", ActionTargetName(name), !result.Flags.HasFlag(ProcessActionFlags.EfficiencyAvailable)
                    ? Loc.T("nezjištěn") : result.Flags.HasFlag(ProcessActionFlags.EfficiencyOn) ? Loc.T("zapnutý") : Loc.T("vypnutý"))));
            }
            // The choice starts at the opposite of the current state, which is what the user usually wants.
            priority.SelectedItem = query.Results.All(result => result.Flags.HasFlag(ProcessActionFlags.EfficiencyOn)) ? off : on;
            AutomationProperties.SetName(priority, Loc.T("Režim efektivity")); content.Children.Add(priority);
        } else if (command is ProcessActionCommand.IoPriority or ProcessActionCommand.MemoryPriority) {
            bool io = command == ProcessActionCommand.IoPriority;
            var availability = io ? ProcessActionFlags.IoPriorityAvailable : ProcessActionFlags.MemoryPriorityAvailable;
            priority = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            foreach (int value in io ? ProcessPriorities.IoChoices : ProcessPriorities.MemoryChoices)
                priority.Items.Add(new ActionPriority((uint)value, io ? ProcessPriorities.IoName(value) : ProcessPriorities.MemoryName(value)));
            foreach (var result in query!.Results) {
                var name = rows.First(row => row.Key == result.Target.Key);
                string shown = !result.Flags.HasFlag(availability) ? Loc.T("nedostupná")
                    : (io ? ProcessPriorities.IoName((int)result.IoPriority) : ProcessPriorities.MemoryName((int)result.MemoryPriority)).ToLower(Loc.Culture);
                content.Children.Add(ActionText(io ? Loc.F("{0}: současná priorita vstupu a výstupu {1}", ActionTargetName(name), shown)
                    : Loc.F("{0}: současná priorita paměti {1}", ActionTargetName(name), shown)));
            }
            uint first = io ? query.Results[0].IoPriority : query.Results[0].MemoryPriority;
            uint current = query.Results.All(result => result.Flags.HasFlag(availability) && (io ? result.IoPriority : result.MemoryPriority) == first) ? first : uint.MaxValue;
            priority.SelectedItem = priority.Items.OfType<ActionPriority>().FirstOrDefault(option => option.Value == current);
            AutomationProperties.SetName(priority, io ? Loc.T("Nová priorita vstupu a výstupu") : Loc.T("Nová priorita paměti")); content.Children.Add(priority);
        } else if (command == ProcessActionCommand.Affinity) {
            var result = query!.Results[0];
            if (!result.Flags.HasFlag(ProcessActionFlags.AffinityAvailable)) {
                await ActionMessageAsync(Loc.T("Spřažení není dostupné"), rows,
                    Loc.T("Toto nastavení vyžaduje jedinou ověřenou skupinu procesorů a dostupné masky procesu i systému. Výchozí CPU sets napříč skupinami mají samostatnou nabídku.")
                    + WindowsError(result.AffinityError)); return null;
            }
            group = result.Group;
            content.Children.Add(ActionText(Loc.F("Skupina {0} · současná maska 0x{1} · dostupná 0x{2}", group, result.ProcessMask.ToString("X"), result.SystemMask.ToString("X"))));
            var choices = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 8, ItemWidth = 80, ItemHeight = 34 };
            for (int cpu = 0; cpu < 64; ++cpu) {
                ulong mask = 1ul << cpu;
                if ((result.SystemMask & mask) == 0) continue;
                var choice = new CheckBox { Content = "CPU " + cpu + CoreMark(result.Group, (uint)cpu, " · {0}"), IsChecked = (result.ProcessMask & mask) != 0, FontSize = 12, MinWidth = 0 };
                processors.Add((choice, mask)); choices.Children.Add(choice);
            }
            content.Children.Add(choices); content.Children.Add(ActionText(Loc.T("Vyberte alespoň jeden procesor. CPU sets se tímto ovládáním nenastavují.")));
        }
        var dialog = ActionDialog(ActionTitle(command), content); dialog.PrimaryButtonText = Loc.T("Provést"); dialog.CloseButtonText = Loc.T("Zrušit");
        dialog.DefaultButton = ContentDialogButton.Close;
        bool Ready() {
            if (priority is not null) { valid = priority.SelectedItem is ActionPriority; argument = (priority.SelectedItem as ActionPriority)?.Value ?? 0; }
            if (processors.Count > 0) { argument = processors.Aggregate(0ul, (mask, item) => item.Choice.IsChecked == true ? mask | item.Mask : mask); valid = argument != 0; }
            return valid;
        }
        void Refresh() => dialog.IsPrimaryButtonEnabled = !processActionsClosed && ActionSelectionUnchanged(rows) && Ready();
        if (priority is not null) priority.SelectionChanged += (_, _) => Refresh();
        foreach (var item in processors) { item.Choice.Checked += (_, _) => Refresh(); item.Choice.Unchecked += (_, _) => Refresh(); }
        dialog.PrimaryButtonClick += (_, args) => { if (!ActionSelectionUnchanged(rows) || !Ready()) args.Cancel = true; };
        processActionInputReady = Ready; processActionDialog = dialog; Refresh();
        var choiceResult = await dialog.ShowAsync(); processActionDialog = null; processActionInputReady = null;
        return choiceResult == ContentDialogResult.Primary ? ActionRequest(command, rows, argument, group) : null;
    }

    private Task<ProcessActionsBatch> ExecuteActionRequestAsync(ProcessActionsRequest request, bool elevated, CancellationToken cancellation)
        => elevated ? elevationBrokerClient.ExecuteAsync(request, cancellation) : processActionsClient.ExecuteAsync(request, cancellation);

    private async Task ExecuteProcessActionAsync(ProcessActionsRequest request, ProcessRow[] rows, CancellationTokenSource operation, bool elevated = false)
    {
        var content = new StackPanel { Spacing = 10 }; content.Children.Add(ActionText(Loc.T("Čekám na výsledek pracovníka. Zrušení čekání nevrátí již provedenou akci.")));
        if (elevated) content.Children.Add(ActionText(Loc.T("Výslovně žádáte zvýšení práv. Následuje UAC (nejvýše 90 s) a vlastní potvrzení správce (60 s); samotná akce má limit 5 s. Nepotvrzený požadavek se automaticky neopakuje.")));
        var dialog = ActionDialog(ActionTitle(request.Command), content); dialog.CloseButtonText = Loc.T("Zrušit čekání");
        bool running = true, done = false; Task? work = null;
        ProcessActionsRequest? retry = null; ProcessRow[] retryRows = [];
        async Task Run() {
            try {
                processActionDispatched = request.Command is not (ProcessActionCommand.Query or ProcessActionCommand.QueryCpuSets);
                var result = await ExecuteActionRequestAsync(request, elevated, operation.Token);
                content.Children.Clear(); AddActionResults(content, rows, result);
                done = await ActionClearlyDoneAsync(result, rows);
                // Consent lifts the same-user rule inside this session and opens elevated processes; other sessions and system processes stay refused.
                // Only the refused targets are sent again, so a target that was already suspended is not suspended twice.
                if (!elevated && !RunningElevated && result.Frame == ProcessActionFrame.Results) {
                    var refused = result.Results.Where(item => item.Reason is ProcessActionReason.OwnerMismatch or ProcessActionReason.AccessDenied)
                        .Select(item => item.Target.Key).ToHashSet();
                    // A tree result lists the descendants too; the tree request is repeated from its root.
                    bool tree = request.Command == ProcessActionCommand.TerminateTree;
                    retryRows = tree ? refused.Count > 0 ? rows : [] : rows.Where(row => refused.Contains(row.Key)).ToArray();
                    if (retryRows.Length > 0) retry = tree ? request : request with { Targets = request.Targets.Where(target => refused.Contains(target.Key)).ToArray() };
                }
            } catch (ProcessTreeActionsUnknownException error) {
                content.Children.Clear(); AddUnknownTreeResults(content, rows[0], error.Plan, error.Message);
            } catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or OperationCanceledException) {
                content.Children.Clear();
                string reason = error is OperationCanceledException ? Loc.T("Čekání bylo zrušeno nebo se změnil vybraný proces.") : error.Message;
                foreach (var row in rows) content.Children.Add(ActionText(ActionTargetName(row) + "\n" + Loc.F("Výsledek není známý. Akce se mohla provést. {0}", reason)));
            } finally {
                running = false;
                if (!processActionsClosed) {
                    dialog.CloseButtonText = Loc.T("Zavřít");
                    if (retry is not null) dialog.PrimaryButtonText = Loc.T("Zkusit jako správce");
                    // A plain success needs no second dialog to dismiss; the status bar says what happened.
                    if (done) { dialog.Hide(); Note(Loc.F("{0} – provedeno: {1}", ActionTitle(request.Command), string.Join(", ", rows.Select(ActionTargetName)))); }
                    else Note(Loc.T("Výsledky procesové akce jsou v dialogu."));
                }
            }
        }
        dialog.Opened += (_, _) => work = Run();
        dialog.Closing += (_, args) => { if (running && !processActionsClosed) { args.Cancel = true; operation.Cancel(); } };
        processActionDialog = dialog; var choice = await dialog.ShowAsync();
        if (work is not null) await work;
        processActionDialog = null;
        if (retry is not null && choice == ContentDialogResult.Primary && !processActionsClosed && retryRows.All(Actionable)) {
            processActionTargets = retryRows;
            await ExecuteProcessActionAsync(retry, retryRows, operation, true);
        }
    }

    /// <summary>
    /// True when every target reports the plain success of its command with no error or warning attached.
    /// A termination the worker could not confirm in its own short wait counts once the process has left the process list.
    /// </summary>
    private async Task<bool> ActionClearlyDoneAsync(ProcessActionsBatch result, ProcessRow[] rows)
    {
        if (result.Frame != ProcessActionFrame.Results || result.Error != 0 || result.Results.Length != rows.Length
            || result.Command is not (ProcessActionCommand.Terminate or ProcessActionCommand.Suspend or ProcessActionCommand.Resume
                or ProcessActionCommand.Priority or ProcessActionCommand.Affinity or ProcessActionCommand.Efficiency or ProcessActionCommand.CloseConnection
                or ProcessActionCommand.IoPriority or ProcessActionCommand.MemoryPriority)) return false;
        bool pending = false;
        foreach (var item in result.Results) {
            bool requested = result.Command == ProcessActionCommand.Terminate && item.Outcome == ProcessActionOutcome.TerminationRequested;
            bool accepted = result.Command is ProcessActionCommand.Suspend or ProcessActionCommand.Resume && item.Outcome == ProcessActionOutcome.NativeRequestAccepted;
            bool exited = result.Command == ProcessActionCommand.Terminate && item.Outcome == ProcessActionOutcome.AlreadyExited;
            if (item.Outcome != ProcessActionOutcome.Applied && !requested && !accepted && !exited) return false;
            if (item.Error != 0 || item.NtStatus != 0 || item.Reason is not (ProcessActionReason.None or ProcessActionReason.AlreadySame)) return false;
            // A change confirmed by reading it back is done even though the request could have applied before the confirmation.
            if (item.Flags.HasFlag(ProcessActionFlags.MayHaveApplied) && !requested && !item.Flags.HasFlag(ProcessActionFlags.EffectConfirmed)) return false;
            pending |= requested;
        }
        for (int wait = 0; pending && wait < 30 && !processActionsClosed; ++wait) {
            if (rows.All(row => row.Ended || !model.IsCurrent(row))) return true;
            await Task.Delay(100);
        }
        return !pending;
    }

    private async Task ActionMessageAsync(string title, ProcessRow[] rows, string message)
    {
        if (processActionsClosed) return;
        var content = new StackPanel { Spacing = 10 };
        foreach (var row in rows) content.Children.Add(ActionText(ActionTargetName(row) + "\n" + message));
        processActionDialog = ActionDialog(title, content); await processActionDialog.ShowAsync(); processActionDialog = null;
    }

    /// <summary>Shows the results; true when <paramref name="offerElevation"/> added the retry button and the user chose it.</summary>
    private async Task<bool> ActionResultsAsync(string title, ProcessRow[] rows, ProcessActionsBatch result, bool offerElevation = false)
    {
        if (processActionsClosed) return false;
        var content = new StackPanel { Spacing = 10 }; AddActionResults(content, rows, result);
        processActionDialog = ActionDialog(title, content);
        if (offerElevation) processActionDialog.PrimaryButtonText = Loc.T("Zkusit jako správce");
        bool retry = await processActionDialog.ShowAsync() == ContentDialogResult.Primary; processActionDialog = null;
        return retry && offerElevation;
    }

    private ContentDialog ActionDialog(string title, StackPanel content) => Appearance.Dialog(new ContentDialog {
        Title = title, XamlRoot = root.XamlRoot, CloseButtonText = Loc.T("Zavřít"), DefaultButton = ContentDialogButton.Close,
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(80, Math.Min(460, root.ActualHeight - 280)) }
    });
    private static TextBlock ActionText(string text, uint color = 0x95a4ad) => new() {
        Text = text, FontFamily = UiTypography.Font, FontSize = 12, Foreground = Display.Brush(color),
        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };
    private static string ActionTargetName(ProcessRow row) => row.Name.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ') + " · PID " + row.Key.Pid;
    private sealed record ActionPriority(uint Value, string Name) { public override string ToString() => Name; }
    private static string PriorityName(uint value) => value switch {
        0x40 => Loc.T("nízká"), 0x4000 => Loc.T("podprůměrná"), 0x20 => Loc.T("normální"), 0x8000 => Loc.T("nadprůměrná"), 0x80 => Loc.T("vysoká"),
        0x100 => Loc.T("v reálném čase (nelze nastavit)"), _ => "0x" + value.ToString("X")
    };
    private static string ActionTitle(ProcessActionCommand command) => command switch {
        ProcessActionCommand.CloseWindows => Loc.T("Požádat o zavření oken"), ProcessActionCommand.Terminate => Loc.T("Ukončit proces"),
        ProcessActionCommand.TerminateTree => Loc.T("Ukončit strom procesů"),
        ProcessActionCommand.Suspend => Loc.T("Pozastavit proces"), ProcessActionCommand.Resume => Loc.T("Obnovit běh procesu"),
        ProcessActionCommand.Priority => Loc.T("Změnit prioritu"), ProcessActionCommand.Affinity => Loc.T("Spřažení procesorů"),
        ProcessActionCommand.Efficiency => Loc.T("Režim efektivity"),
        ProcessActionCommand.IoPriority => Loc.T("Priorita vstupu a výstupu"), ProcessActionCommand.MemoryPriority => Loc.T("Priorita paměti"),
        ProcessActionCommand.CpuSets or ProcessActionCommand.QueryCpuSets => Loc.T("Výchozí CPU sets"),
        ProcessActionCommand.CloseHandle => Loc.T("Zavřít handle v procesu"), ProcessActionCommand.CloseConnection => Loc.T("Zavřít spojení"),
        ProcessActionCommand.TaskManager => Loc.T("Správce úloh Windows"), _ => Loc.T("Nastavení procesu")
    };
    private static string ActionExplanation(ProcessActionCommand command) => command switch {
        ProcessActionCommand.CloseWindows => Loc.T("Pošle požadavek na zavření viditelným oknům vybraných procesů. Aplikace může nabídnout uložení; skutečné zavření není zaručené."),
        ProcessActionCommand.Terminate => Loc.T("Ukončí vybrané procesy bez nabídky uložení. Neuložená data mohou být ztracena."),
        ProcessActionCommand.TerminateTree => Loc.T("Pracovník znovu zjistí potomky tohoto kořene a ukončí ověřené děti před rodičem. Neuložená data mohou být ztracena. Nejvýše 256 cílů, tři průchody a pět sekund. Průchod není atomický; nově vzniklé nebo neověřitelné potomky nemusí zahrnout. Zrušení čekání provedené zásahy nevrací."),
        ProcessActionCommand.Suspend => Loc.T("Požádá systém o pozastavení procesu. Jeho okna přestanou reagovat a prostředky zůstanou obsazené."),
        ProcessActionCommand.Resume => Loc.T("Požádá systém o obnovení procesu. Výsledek nezaručuje běh všech vláken pozastavených jinými nástroji."),
        ProcessActionCommand.Priority => Loc.T("Nastaví prioritu plánování času CPU u vybraných procesů. Priorita V reálném čase není v nabídce."),
        ProcessActionCommand.Affinity => Loc.T("Omezí proces na vybrané logické procesory v jediné skupině."),
        ProcessActionCommand.Efficiency => Loc.T("Režim efektivity sníží prioritu procesu a požádá Windows o úsporné plánování (EcoQoS), jako Správce úloh. Vypnutí vrátí normální prioritu."),
        ProcessActionCommand.IoPriority => Loc.T("Nastaví, jak přednostně proces čte z disků a zapisuje na ně. Proces s nízkou prioritou čeká za ostatními. Vysokou prioritu Windows běžným programům nepřidělí."),
        ProcessActionCommand.MemoryPriority => Loc.T("Nastaví, jak dlouho Windows drží stránky procesu v paměti. Při nedostatku RAM odebírá nejdřív stránky procesů s nízkou prioritou paměti."),
        ProcessActionCommand.CpuSets => Loc.T("Nastaví výchozí výběr logických procesorů i napříč skupinami. Výslovné volby jednotlivých vláken a pevné spřažení mají přednost. Potvrzení nastavení neříká, na kterém procesoru vlákno skutečně běží."), _ => ""
    };
    private static string WindowsError(uint error) => error == 0 ? "" : " Windows " + error + " (0x" + error.ToString("X8") + ").";

    private static void AddActionResults(StackPanel content, ProcessRow[] rows, ProcessActionsBatch result)
    {
        string brokerStatus = ElevationBrokerClient.Status(result.Error);
        if (brokerStatus.Length > 0) content.Children.Add(ActionText(brokerStatus));
        if (result.Command == ProcessActionCommand.TerminateTree) { AddTreeActionResults(content, rows[0], result); return; }
        if (result.Command is ProcessActionCommand.QueryCpuSets or ProcessActionCommand.CpuSets) { AddCpuSetsResults(content, rows[0], result); return; }
        content.Children.Add(ActionText(Loc.F("Odpověď {0} · {1}", result.ReceivedAt.LocalDateTime.ToString("HH:mm:ss"), ActionTitle(result.Command))));
        foreach (var row in rows) {
            string text = ActionTargetName(row) + "\n";
            if (result.Frame != ProcessActionFrame.Results) text += (result.Accepted ? Loc.T("Výsledek není známý. Akce se mohla provést.") : Loc.T("Pracovník požadavek nepřijal; akce nebyla provedena.")) + WindowsError(result.Error);
            else text += ActionResultText(result.Results.First(value => value.Target.Key == row.Key), result.Command);
            content.Children.Add(ActionText(text, 0xe9eef0));
        }
    }

    internal static string ActionResultText(ProcessActionResult result, ProcessActionCommand command)
    {
        if (command == ProcessActionCommand.TaskManager)
            return ReplacementText.Result(result) + WindowsError(result.Error) + "\n" + Loc.F("Aktuální stav: {0}", CurrentReplacementText());
        string text = result.Outcome switch {
            ProcessActionOutcome.Inspected => Loc.T("Nastavení bylo načteno."), ProcessActionOutcome.Applied => command is ProcessActionCommand.Terminate or ProcessActionCommand.TerminateTree ? Loc.T("Konec tohoto procesu byl potvrzen.")
                : command == ProcessActionCommand.CloseHandle ? result.Flags.HasFlag(ProcessActionFlags.ObjectMatched)
                    ? Loc.T("Handle byl zavřen. Název nebo otisk zavřeného objektu odpovídá potvrzenému objektu.")
                    : Loc.T("Zavřen objekt stejného typu a přístupu; totožnost s potvrzeným objektem nelze prokázat.")
                : command == ProcessActionCommand.CloseConnection ? Loc.T("Spojení je zavřené, Windows ho už nevede jako navázané.") : Loc.T("Změna byla ověřena zpětným čtením."),
            ProcessActionOutcome.CloseRequested => Loc.T("Požadavek na zavření byl odeslán; zavření není potvrzené."), ProcessActionOutcome.TerminationRequested => Loc.T("Požadavek na ukončení byl přijat; konec procesu zatím není potvrzený."),
            ProcessActionOutcome.NativeRequestAccepted => Loc.T("Systém přijal požadavek. Stav všech vláken není potvrzený."), ProcessActionOutcome.Refused => Loc.T("Akce byla odmítnuta."),
            ProcessActionOutcome.IdentityChanged => result.Flags.HasFlag(ProcessActionFlags.MayHaveApplied) ? Loc.T("Identita procesu se změnila; výsledek není ověřený.") : Loc.T("Identita procesu se změnila. Akce nebyla provedena."),
            ProcessActionOutcome.AlreadyExited => Loc.T("Proces už skončil."),
            ProcessActionOutcome.NotPerformed => Loc.T("Zásah nebyl proveden."),
            ProcessActionOutcome.Unsupported => Loc.T("Operace není pro tento cíl podporovaná."), ProcessActionOutcome.Unverified => Loc.T("Výsledek nebyl ověřen. Akce se mohla provést."), _ => Loc.T("Akce skončila chybou.")
        };
        if (result.Reason != ProcessActionReason.None) text += " " + ActionReasonText(result.Reason);
        text += WindowsError(result.Error);
        if (result.NtStatus != 0) text += " NTSTATUS 0x" + unchecked((uint)result.NtStatus).ToString("X8") + ".";
        if (result.Flags.HasFlag(ProcessActionFlags.MayHaveApplied) && result.Outcome != ProcessActionOutcome.Unverified
            && !result.Flags.HasFlag(ProcessActionFlags.EffectConfirmed)) text += " " + Loc.T("Akce se mohla provést.");
        if (command == ProcessActionCommand.CloseWindows) text += " " + Loc.F("Odesláno oknům: {0}, chyby odeslání: {1}.", result.WindowsPosted, result.WindowsFailed);
        return text;
    }
    private static string ActionReasonText(ProcessActionReason reason) => reason switch {
        ProcessActionReason.InvalidTarget => Loc.T("Neplatný cíl."), ProcessActionReason.OwnOrParent => Loc.T("Pracovník ani řídicí aplikace nejsou povoleným cílem."),
        ProcessActionReason.SystemTarget => Loc.T("Systémový proces nebo proces služby."), ProcessActionReason.Critical => Loc.T("Kritický proces systému."),
        ProcessActionReason.Protected => Loc.T("Chráněný proces."), ProcessActionReason.OwnerMismatch => Loc.T("Cíl patří jinému uživateli nebo relaci."),
        ProcessActionReason.AccessDenied => Loc.T("Windows odmítl přístup."), ProcessActionReason.IdentityUnverifiable => Loc.T("Identitu nelze ověřit."),
        ProcessActionReason.RawTimeMismatch => Loc.T("Čas vytvoření neodpovídá výběru."), ProcessActionReason.NoWindows => Loc.T("Proces nemá vhodné viditelné okno."),
        ProcessActionReason.WindowMismatch => Loc.T("Okno už nepatří tomuto procesu."), ProcessActionReason.InvalidArgument => Loc.T("Nepovolená hodnota nastavení."),
        ProcessActionReason.MultipleGroups => Loc.T("Více skupin procesorů není podporováno."), ProcessActionReason.PartialClose => Loc.T("Některá okna požadavek nepřijala."),
        ProcessActionReason.ReadbackMismatch => Loc.T("Zpětné čtení nepotvrdilo požadovanou hodnotu."), ProcessActionReason.ProtectionUnverifiable => Loc.T("Ochranu cíle nelze ověřit."),
        ProcessActionReason.ParentUnavailable => Loc.T("Identitu řídicí aplikace nelze ověřit."), ProcessActionReason.AlreadySame => Loc.T("Hodnota už byla nastavená."),
        ProcessActionReason.WindowLimit => Loc.T("Byl překročen omezený počet oken."), ProcessActionReason.NativeUnavailable => Loc.T("Potřebná systémová funkce není dostupná."),
        ProcessActionReason.TreeBoundary => Loc.T("Vazbu na potvrzený strom nelze ověřit."), ProcessActionReason.TreeBudget => Loc.T("Pro tento cíl nezbyl čas v omezeném průchodu."),
        ProcessActionReason.TreeCensus => Loc.T("Nový inventář stromu není dostupný."), ProcessActionReason.TreeUncertain => Loc.T("Zásah nebyl bezpečně ověřitelný."),
        ProcessActionReason.HandleMissing => Loc.T("Handle s touto hodnotou už v procesu není."),
        ProcessActionReason.HandleChanged => Loc.T("Pod hodnotou handle je jiný objekt, typ nebo přístup než při potvrzení."),
        ProcessActionReason.HandleUnverifiable => Loc.T("Objekt handle nelze ověřit."),
        ProcessActionReason.HandleProtected => Loc.T("Handle je chráněný proti zavření."),
        ProcessActionReason.ConnectionMissing => Loc.T("Spojení už v tabulce Windows není."),
        ProcessActionReason.ConnectionChanged => Loc.T("Spojení už nepatří tomuto procesu nebo není navázané."), _ => ""
    };
}
