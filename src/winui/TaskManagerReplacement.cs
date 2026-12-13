using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Czech texts for the Windows Task Manager replacement; pure so the mapping can be checked without a window.</summary>
internal static class ReplacementText
{
    internal static string Title(ReplacementState state) => state.Error != 0 ? Loc.T("Stav se nepodařilo přečíst") : state.Status switch {
        ReplacementStatus.NotRegistered => Loc.T("Nenastaveno"),
        ReplacementStatus.ThisInstall => Loc.T("Nastaveno na tuto instalaci"),
        ReplacementStatus.OtherNks => Loc.T("Nastaveno na jinou instalaci NKS (stará cesta)"),
        _ => Loc.T("Nastaveno na jiný program")
    };

    internal static string Detail(ReplacementState state)
    {
        if (state.Error != 0) return "Windows " + state.Error + " (0x" + state.Error.ToString("X8") + ").";
        string command = Printable(state.Debugger);
        string restore = state.HasBackup
            ? state.BackupRestorable ? Loc.T("Vypnutím se obnoví původní program.")
                : Loc.T("Původní program chybí nebo ho mohou měnit i běžní uživatelé, proto se nebude obnovovat; vypnutím se registrace jen odstraní.")
            : Loc.T("Vypnutím se registrace odstraní a Správce úloh Windows se bude spouštět jako dříve.");
        return state.Status switch {
            ReplacementStatus.NotRegistered => Loc.T("Správce úloh Windows se spouští jako dříve."),
            ReplacementStatus.ThisInstall => Loc.F("Příkaz: {0}", command) + "\n" + restore,
            ReplacementStatus.OtherNks => Loc.F("Příkaz: {0}", command) + "\n" + Loc.T("Zapnutím se cesta opraví na tuto instalaci.") + " " + restore,
            _ => Loc.F("Příkaz: {0}", command) + "\n" + Loc.T("Zapnutím se tento příkaz uloží a přepíše; vypnutím se obnoví. Cizí registraci NKS sama nevypíná.")
        };
    }

    /// <summary>Result of an elevated change as returned by the broker; the current state is appended by the caller.</summary>
    internal static string Result(ProcessActionResult result)
    {
        string text = result.Outcome switch {
            ProcessActionOutcome.Applied => Loc.T("Registrace Správce úloh Windows byla změněna."),
            ProcessActionOutcome.Inspected => Loc.T("Nic se nezměnilo, registrace už byla v požadovaném stavu."),
            ProcessActionOutcome.Refused => Loc.T("Správce úloh je nastaven na jiný program než NKS. Registrace zůstala beze změny."),
            _ => Loc.T("Změna registrace skončila chybou.")
        };
        if (result.Outcome == ProcessActionOutcome.Applied && result.Reason == ProcessActionReason.ProtectionUnverifiable)
            text += " " + Loc.T("Původní program chybí nebo ho mohou měnit i běžní uživatelé, proto nebyl obnoven a registrace byla jen odstraněna.");
        if (result.Outcome == ProcessActionOutcome.Error && result.Flags.HasFlag(ProcessActionFlags.MayHaveApplied)) text += " " + Loc.T("Změna se mohla částečně provést.");
        return text;
    }

    private static string Printable(string value) => string.Create(value.Length, value, (span, source) => {
        for (int i = 0; i < span.Length; ++i) span[i] = char.IsControl(source[i]) ? ' ' : source[i];
    });
}

public sealed partial class MainWindow
{
    private bool replacementBusy;

    private void AddReplacementMenu(MenuFlyout menu)
    {
        var item = new MenuFlyoutItem { Text = Loc.T("Nahradit Správce úloh Windows…") };
        AutomationProperties.SetAutomationId(item, "taskmgr-replacement");
        item.Click += async (_, _) => await ChangeReplacementAsync();
        menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(item);
    }

    /// <summary>Opens the replacement dialog for the gear menu and the settings page; the settings row then shows the state the change left.</summary>
    private async Task ChangeReplacementAsync()
    {
        // The dialog below has no guard against these; a second open ContentDialog throws.
        if (shortcutsOpen || runTaskOpen || serviceActionBusy || userActionBusy) return;
        await ShowReplacementAsync();
        await RefreshReplacementSettingAsync();
    }

    /// <summary>Reads the registration off the UI thread and shows it as the sentence of the settings row.</summary>
    private async Task RefreshReplacementSettingAsync()
    {
        if (!settingsOpen) return;
        string path = Environment.ProcessPath ?? "", text;
        try { text = ReplacementText.Title(await Task.Run(() => NativeReplacement.Read(path))); }
        catch (NativeMonitorException) { text = Loc.T("nelze přečíst"); }
        if (!processActionsClosed) SetSettingNote("replace-task-manager", Loc.F("Stav: {0}", text));
    }

    private static string CurrentReplacementText()
    {
        try {
            var state = NativeReplacement.Read(Environment.ProcessPath ?? "");
            return ReplacementText.Title(state) + (state.Status is ReplacementStatus.NotRegistered || state.Error != 0 ? "" : " · " + state.Debugger);
        } catch (NativeMonitorException) { return Loc.T("nelze přečíst"); }
    }

    private async Task ShowReplacementAsync()
    {
        if (replacementBusy || processActionBusy || processActionsClosed) return;
        replacementBusy = true;
        using var operation = new CancellationTokenSource(); processActionOperation = operation;
        try {
            string path = Environment.ProcessPath ?? "";
            ReplacementState? state = null;
            try { state = await Task.Run(() => NativeReplacement.Read(path)); }
            catch (NativeMonitorException error) { footer.Text = Loc.F("Stav náhrady Správce úloh nelze přečíst: {0}", error.Message); return; }
            if (processActionsClosed) return;
            var own = model.Processes.FirstOrDefault(row => row.Key.Pid == Environment.ProcessId);
            bool identity = own is not null && model.IsCurrent(own) && !own.Stale && !own.Key.Boot.IsEmpty
                && own.Key.Kind is GenerationKind.CreationTime or GenerationKind.SequenceNumber && own.Key.Generation != 0 && own.Created100ns != 0;
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            bool installed = programFiles.Length > 0 && path.StartsWith(programFiles.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            bool trusted = PublisherTrust.IsConfigured(PublisherPolicy.Broker), readable = state.Error == 0;
            // Without a signed broker the change runs once through UAC in the installed update worker.
            bool ready = !trusted || identity;
            bool canEnable = ready && installed && readable && state.Status != ReplacementStatus.ThisInstall;
            bool canDisable = ready && readable && state.Status is ReplacementStatus.ThisInstall or ReplacementStatus.OtherNks;

            var content = new StackPanel { Spacing = 10, MinWidth = 320 };
            content.Children.Add(ActionText(Loc.T("Ctrl+Shift+Esc, Ctrl+Alt+Del → Správce úloh, hlavní panel, Win+X a Win+R taskmgr pak otevřou NKS Task Manager.")
                + " " + Loc.T("Systémový soubor se nemění, zabezpečená obrazovka Windows zůstává stejná.")));
            content.Children.Add(ActionText(Loc.F("Stav: {0}", ReplacementText.Title(state)), 0xe9eef0));
            content.Children.Add(ActionText(ReplacementText.Detail(state)));
            if (trusted && !identity) content.Children.Add(ActionText(Loc.T("Vlastní proces ještě není v seznamu s ověřenou identitou. Zkuste to za chvíli.")));
            if (!installed) content.Children.Add(ActionText(ElevationBrokerClient.Status(0xe04e0004) + " "
                + Loc.T("Nainstalujte aplikaci pro všechny uživatele; instalátor tuto volbu nabídne hned na začátku."), 0xe9eef0));
            if (canEnable || canDisable)
                content.Children.Add(ActionText(Loc.T("Změna platí pro celý počítač a vyžaduje práva správce: následuje UAC a vlastní potvrzení. Po zapnutí poběží NKS s právy správce, kdykoli se Správce úloh spustí se zvýšenými právy.")));

            var dialog = ActionDialog(Loc.T("Nahradit Správce úloh Windows"), content);
            if (canEnable || canDisable) {
                dialog.PrimaryButtonText = Loc.T("Zapnout…"); dialog.IsPrimaryButtonEnabled = canEnable;
                dialog.SecondaryButtonText = Loc.T("Vypnout…"); dialog.IsSecondaryButtonEnabled = canDisable;
            }
            dialog.CloseButtonText = Loc.T("Zavřít"); dialog.DefaultButton = ContentDialogButton.Close;
            processActionDialog = dialog;
            var choice = await dialog.ShowAsync(); processActionDialog = null;
            if (choice == ContentDialogResult.None || processActionsClosed) return;
            if (!trusted) { await RunReplacementWorkerAsync(choice == ContentDialogResult.Primary); return; }
            if (own is null) return;
            await ExecuteProcessActionAsync(ActionRequest(ProcessActionCommand.TaskManager, [own], choice == ContentDialogResult.Primary ? 1ul : 2ul), [own], operation, elevated: true);
        } finally {
            processActionOperation = null; processActionDialog = null; processActionDispatched = false; replacementBusy = false;
        }
    }

    /// <summary>Enables or releases the replacement through the installed update worker, elevated by UAC.</summary>
    private async Task RunReplacementWorkerAsync(bool enable)
    {
        string text;
        try {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "nks-update-worker.exe"), enable ? "--enable-taskmgr" : "--release-taskmgr") {
                UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };
            using var worker = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException();
            await worker.WaitForExitAsync();
            text = worker.ExitCode switch {
                0 => Loc.T("Registrace Správce úloh Windows byla změněna."),
                4 => ElevationBrokerClient.Status(0xe04e0005),
                _ => Loc.T("Změna registrace skončila chybou.")
            };
        } catch (System.ComponentModel.Win32Exception error) {
            text = error.NativeErrorCode == 1223 ? Loc.T("Změna byla zrušena v okně UAC.") : Loc.T("Změna registrace skončila chybou.");
        }
        footer.Text = text + " " + Loc.F("Stav: {0}", CurrentReplacementText());
    }
}

internal static class ReplacementTextChecks
{
    internal static void Run()
    {
        ReplacementState State(ReplacementStatus status, bool backup = false, bool restorable = false, uint error = 0, string debugger = "")
            => new(status, backup, restorable, error, debugger);
        Require(ReplacementText.Title(State(ReplacementStatus.NotRegistered)) == Loc.T("Nenastaveno"), "Unregistered state text changed.");
        Require(ReplacementText.Title(State(ReplacementStatus.ThisInstall)) == Loc.T("Nastaveno na tuto instalaci"), "This-install state text changed.");
        Require(ReplacementText.Title(State(ReplacementStatus.OtherNks)) == Loc.T("Nastaveno na jinou instalaci NKS (stará cesta)"), "Other-install state text changed.");
        Require(ReplacementText.Title(State(ReplacementStatus.Foreign)) == Loc.T("Nastaveno na jiný program"), "Foreign state text changed.");
        Require(ReplacementText.Title(State(ReplacementStatus.NotRegistered, error: 5)) == Loc.T("Stav se nepodařilo přečíst"), "A read failure was shown as a state.");
        Require(ReplacementText.Detail(State(ReplacementStatus.Foreign, debugger: "\"C:\\Tools\\procexp.exe\"\u0007")).Contains(Loc.F("Příkaz: {0}", "\"C:\\Tools\\procexp.exe\" "), StringComparison.Ordinal),
            "The foreign command was not shown with control characters neutralized.");
        Require(ReplacementText.Detail(State(ReplacementStatus.ThisInstall, true, false)).Contains(Loc.T("Původní program chybí nebo ho mohou měnit i běžní uživatelé, proto se nebude obnovovat; vypnutím se registrace jen odstraní."), StringComparison.Ordinal),
            "An unrestorable backup was promised as restorable.");
        Require(ElevationBrokerClient.Status(0xe04e0004) == Loc.T("Náhradu lze zapnout jen z instalace v Program Files.")
            && ElevationBrokerClient.Status(0xe04e0005) == Loc.T("Složka instalace není chráněná proti zápisu běžných uživatelů."), "Replacement refusal codes lost their text.");

        var key = new ProcessKey(new(1, 2), 100, GenerationKind.CreationTime, 7);
        var request = ProcessActionsProtocol.Request(new(ProcessActionCommand.TaskManager, [new(key, 7)], 1));
        Require(request.Length == 112 && System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(6)) == 11
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(40)) == 1, "The replacement request was encoded incorrectly.");
        foreach (ulong argument in new[] { 0ul, 3ul }) {
            try { ProcessActionsProtocol.Request(new(ProcessActionCommand.TaskManager, [new(key, 7)], argument)); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("An unknown replacement option was encoded.");
        }
        Require(Answer(request, ProcessActionOutcome.Applied, ProcessActionReason.None, ProcessActionFlags.EffectConfirmed).Results[0].Outcome == ProcessActionOutcome.Applied, "A confirmed replacement change was rejected.");
        Require(Answer(request, ProcessActionOutcome.Inspected, ProcessActionReason.AlreadySame, 0).Results[0].Reason == ProcessActionReason.AlreadySame, "An unchanged replacement was rejected.");
        Require(Answer(request, ProcessActionOutcome.Refused, ProcessActionReason.OwnerMismatch, 0).Results[0].Outcome == ProcessActionOutcome.Refused, "A foreign registration answer was rejected.");
        try { Answer(request, ProcessActionOutcome.Applied, ProcessActionReason.None, 0); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("A replacement change without confirmation was accepted.");
    }

    private static ProcessActionsBatch Answer(byte[] request, ProcessActionOutcome outcome, ProcessActionReason reason, ProcessActionFlags flags)
    {
        var header = new byte[64]; request.AsSpan(0, 8).CopyTo(header); request.AsSpan(16, 24).CopyTo(header.AsSpan(16));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 112);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)ProcessActionFrame.Results);
        var row = new byte[112]; request.AsSpan(64, 40).CopyTo(row);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(48), (uint)outcome);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(52), (uint)reason);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(64), (uint)flags);
        return ProcessActionsProtocol.Response(header, row, request);
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
