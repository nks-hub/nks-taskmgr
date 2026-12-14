using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Rules for deleting startup items and services that the confirmation and the menus share.</summary>
internal static class BackupRules
{
    /// <summary>Run, RunOnce and Startup folder items can be deleted; tasks, packaged apps and items set by policy cannot.</summary>
    internal static bool StartupDeletable(StartupSource source, bool policy) => !policy && source is StartupSource.UserRun or StartupSource.UserRunOnce
        or StartupSource.MachineRun or StartupSource.MachineRunOnce or StartupSource.MachineRun32 or StartupSource.MachineRunOnce32
        or StartupSource.UserFolder or StartupSource.CommonFolder;

    /// <summary>Items of the whole computer: their registry key or folder belongs to administrators.</summary>
    internal static bool StartupMachineWide(StartupSource source) => source is StartupSource.MachineRun or StartupSource.MachineRunOnce
        or StartupSource.MachineRun32 or StartupSource.MachineRunOnce32 or StartupSource.CommonFolder;

    /// <summary>True when a service runs under an account whose password a backup cannot keep: all but the built-in, virtual and managed accounts.</summary>
    internal static bool AccountNeedsPassword(string account) => account.Length > 0 && !account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
        && !account.EndsWith('$') && !account.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase) && !account.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase);

    internal static string Kind(BackupKind kind) => kind switch {
        BackupKind.StartupRegistry => Loc.T("Položka registru po spuštění"), BackupKind.StartupFile => Loc.T("Soubor ve složce Po spuštění"), _ => Loc.T("Služba")
    };

    /// <summary>The creation time of a backup in local time; the text as it is when it cannot be read.</summary>
    internal static string Created(string iso) => DateTime.TryParseExact(iso, "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var time) ? Display.Timestamp(time.ToLocalTime()) : iso;

    internal static string Refusal(ServiceRefusal refusal, uint error = 0) => refusal switch {
        ServiceRefusal.Driver => Loc.T("Ovladače se tady nemažou."), ServiceRefusal.Essential => Loc.T("Patří k základním službám Windows."),
        ServiceRefusal.UserService => Loc.T("Uživatelské služby vytváří Windows samo pro každé přihlášení, proto se tady nemažou."),
        ServiceRefusal.Unreadable => Loc.T("Nastavení služby nejde přečíst celé, a proto se nic nemaže.") + (error != 0 ? " " + new System.ComponentModel.Win32Exception((int)error).Message : ""),
        ServiceRefusal.TooLarge => Loc.T("Služba má v registru víc dat, než kolik záloha udrží, a proto se nic nemaže."),
        _ => Loc.T("Její program je součástí Windows.")
    };

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(StartupDeletable(StartupSource.UserRun, false) && StartupDeletable(StartupSource.CommonFolder, false) && StartupDeletable(StartupSource.MachineRunOnce32, false)
            && !StartupDeletable(StartupSource.UserRun, true) && !StartupDeletable(StartupSource.ScheduledTask, false) && !StartupDeletable(StartupSource.PackagedApp, false),
            "The startup items that can be deleted were not told from those that cannot.");
        Require(StartupMachineWide(StartupSource.MachineRun) && StartupMachineWide(StartupSource.CommonFolder) && StartupMachineWide(StartupSource.MachineRunOnce)
            && !StartupMachineWide(StartupSource.UserRun) && !StartupMachineWide(StartupSource.UserFolder), "A machine-wide startup item was not recognised.");
        Require(!AccountNeedsPassword("") && !AccountNeedsPassword("LocalSystem") && !AccountNeedsPassword(@"NT AUTHORITY\LocalService") && !AccountNeedsPassword(@"NT SERVICE\Invented")
            && !AccountNeedsPassword(@"DOMAIN\managed$") && AccountNeedsPassword(@".\InventedUser") && AccountNeedsPassword(@"DOMAIN\InventedUser"), "An account was judged wrongly.");
        Require(Created("2026-12-14T10:15:30Z") != "2026-12-14T10:15:30Z" && Created("not a time") == "not a time", "The time of a backup was not converted or left as it was.");
        Require(Kind(BackupKind.Service) != Kind(BackupKind.StartupFile) && Refusal(ServiceRefusal.Driver) != Refusal(ServiceRefusal.Essential), "The kinds or refusals were not told apart.");
    }
}

public sealed partial class MainWindow
{
    private bool BackupDialogBlocked() => runTaskOpen || shortcutsOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy;

    private static string BackupWindowsError(uint error) => new System.ComponentModel.Win32Exception((int)error).Message;

    private async Task BackupMessageAsync(string title, string message)
    {
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = title, XamlRoot = root.XamlRoot, Content = ServiceActionText(message, 0xe9eef0), CloseButtonText = Loc.T("Zavřít"), DefaultButton = ContentDialogButton.Close
        });
        await dialog.ShowAsync();
    }

    private async Task<bool> BackupConfirmAsync(string title, IEnumerable<(string Text, bool Mono)> lines, string primary)
    {
        var body = new StackPanel { Spacing = 8, MinWidth = 320 };
        foreach (var (text, mono) in lines) {
            var block = ServiceActionText(text, 0xe9eef0);
            if (mono) block.FontFamily = UiTypography.Mono;
            body.Children.Add(block);
        }
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = title, XamlRoot = root.XamlRoot, Content = body, PrimaryButtonText = primary, CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close
        });
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>"Smazat službu…": checks the refusal and the rights first, names what goes, writes the backup and deletes.</summary>
    private async Task DeleteServiceAsync(ServiceRow row)
    {
        if (BackupDialogBlocked() || startupClosed) return;
        runTaskOpen = true;
        try {
            string name = row.Name, title = row.Title, command = row.Config.Command, account = row.Config.Account;
            var check = await Task.Run(() => NativeBackup.DeleteService(name, true));
            if (check.Refusal != ServiceRefusal.None) {
                await BackupMessageAsync(Loc.F("Službu {0} nelze smazat", title), BackupRules.Refusal(check.Refusal, check.Error)); return;
            }
            if (check.Error == 5 && !RunningElevated) {
                runTaskOpen = false;
                await OfferRestartElevatedAsync(Loc.F("Službu „{0}“ může smazat jen správce.", title)); return;
            }
            if (check.Error != 0) { await BackupMessageAsync(Loc.F("Službu {0} nelze smazat", title), BackupWindowsError(check.Error)); return; }
            var lines = new List<(string, bool)> {
                (Loc.F("Služba: {0}", name), true), (Loc.F("Program: {0}", command.Length > 0 ? command : "—"), true),
                (Loc.T("Před smazáním se uloží záloha: nastavení služby, její závislosti, popis a akce při selhání. Smazanou službu vrátíte příkazem Obnovit smazané."), false)
            };
            if (check.Running) lines.Add((Loc.T("Služba teď běží. Windows ji odstraní, až se zastaví."), false));
            if (BackupRules.AccountNeedsPassword(account)) lines.Add((Loc.F("Služba běží pod účtem {0}. Heslo účtu se nezálohuje, po obnovení ho zadejte znovu.", account), false));
            if (!await BackupConfirmAsync(Loc.F("Smazat službu {0}?", title), lines, Loc.T("Smazat"))) return;
            var done = await Task.Run(() => NativeBackup.DeleteService(name, false));
            if (done.Refusal != ServiceRefusal.None) { await BackupMessageAsync(Loc.F("Službu {0} nelze smazat", title), BackupRules.Refusal(done.Refusal, done.Error)); return; }
            Note(done.Error == 0 ? Loc.F("Služba {0} je smazaná, záloha je uložená.", title) : Loc.F("Službu nelze smazat: {0}", BackupWindowsError(done.Error)));
        } catch (Exception error) when (error is NativeMonitorException or DllNotFoundException or EntryPointNotFoundException) {
            Note(Loc.F("Službu nelze smazat: {0}", error.Message));
        } catch (System.Runtime.InteropServices.COMException) {
            Note(Loc.T("Smazání nelze zobrazit, je otevřený jiný dialog. Nic nebylo smazáno."));
        } finally { runTaskOpen = false; }
    }

    /// <summary>"Smazat položku…" of a Run value or a Startup folder item, with the same order of steps as a service.</summary>
    private async Task DeleteStartupAsync(StartupRow row)
    {
        if (BackupDialogBlocked() || startupClosed || !startupRows.Contains(row) || !BackupRules.StartupDeletable(row.Entry.Source, row.Policy)) return;
        if (BackupRules.StartupMachineWide(row.Entry.Source) && !RunningElevated) {
            await OfferRestartElevatedAsync(Loc.F("Položku „{0}“ spouští Windows pro všechny uživatele, takže ji může smazat jen správce.", row.Title)); return;
        }
        runTaskOpen = true;
        try {
            var lines = new List<(string, bool)> {
                (Loc.F("Umístění: {0}", row.Entry.Location), true), (Loc.F("Příkaz: {0}", row.Entry.Command.Length > 0 ? row.Entry.Command : "—"), true),
                (Loc.T("Před smazáním se uloží záloha: hodnota v registru s typem, nebo soubor ze složky Po spuštění. Smazanou položku vrátíte příkazem Obnovit smazané."), false)
            };
            if (!await BackupConfirmAsync(Loc.F("Smazat položku {0}?", row.Title), lines, Loc.T("Smazat"))) return;
            var source = row.Entry.Source; string name = row.Entry.Name;
            uint error = await Task.Run(() => NativeBackup.DeleteStartup(source, name));
            if (error == 5 && !RunningElevated) {
                runTaskOpen = false;
                await OfferRestartElevatedAsync(Loc.F("Položku „{0}“ může smazat jen správce.", row.Title)); return;
            }
            startupStatus.Text = error == 0 ? Loc.F("Položka {0} je smazaná, záloha je uložená.", row.Title) : Loc.F("Položku nelze smazat: {0}", BackupWindowsError(error));
            await LoadStartupAsync();
            if (view == DesktopView.Startup) { FocusViewList(false); Note(startupStatus.Text); }
        } catch (Exception error) when (error is NativeMonitorException or DllNotFoundException or EntryPointNotFoundException) {
            Note(Loc.F("Položku nelze smazat: {0}", error.Message));
        } catch (System.Runtime.InteropServices.COMException) {
            Note(Loc.T("Smazání nelze zobrazit, je otevřený jiný dialog. Nic nebylo smazáno."));
        } finally { runTaskOpen = false; }
    }

    /// <summary>"Obnovit smazané…": lists the backups and puts the chosen one back.</summary>
    private async Task RestoreDeletedAsync()
    {
        if (BackupDialogBlocked() || startupClosed) return;
        runTaskOpen = true;
        try {
            BackupEntry[] entries;
            try { entries = await Task.Run(NativeBackup.List); }
            catch (Exception loadError) when (loadError is NativeMonitorException or DllNotFoundException or EntryPointNotFoundException) {
                await BackupMessageAsync(Loc.T("Obnovit smazané"), Loc.F("Zálohy nelze načíst: {0}", loadError.Message)); return;
            }
            if (entries.Length == 0) { await BackupMessageAsync(Loc.T("Obnovit smazané"), Loc.T("Žádná smazaná položka není zálohovaná.")); return; }
            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 320, MinWidth = 440 };
            AutomationProperties.SetAutomationId(list, "restore-list"); AutomationProperties.SetName(list, Loc.T("Smazané položky"));
            foreach (var entry in entries) {
                var cell = new StackPanel { Spacing = 2, Padding = new Thickness(0, 4, 0, 4) };
                cell.Children.Add(ServiceActionText(entry.Name + " · " + BackupRules.Kind(entry.Kind) + " · " + BackupRules.Created(entry.Created), 0xe9eef0));
                var detail = ServiceActionText(entry.Detail, 0x95a4ad); detail.FontFamily = UiTypography.Mono; cell.Children.Add(detail);
                if (entry.Account.Length > 0) cell.Children.Add(ServiceActionText(Loc.F("Účet: {0}", entry.Account), 0x95a4ad));
                list.Items.Add(new ListViewItem { Content = cell, Tag = entry });
                AutomationProperties.SetName((ListViewItem)list.Items[^1], entry.Name + ", " + BackupRules.Kind(entry.Kind) + ", " + BackupRules.Created(entry.Created));
            }
            var dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Obnovit smazané"), XamlRoot = root.XamlRoot, Content = list, PrimaryButtonText = Loc.T("Obnovit vybranou položku"), CloseButtonText = Loc.T("Zavřít"),
                DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
            });
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is ListViewItem { Tag: BackupEntry };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedItem is not ListViewItem { Tag: BackupEntry chosen }) return;
            // The folder of the backups is writable by every program of the user, so what a restore would start is named first.
            if (chosen.Kind == BackupKind.Service || chosen.MachineWide) {
                var lines = new List<(string, bool)> {
                    (Loc.F("Obnoví se: {0}", chosen.Name), false), (Loc.F("Spouští: {0}", chosen.Detail), true) };
                if (chosen.Kind == BackupKind.Service) lines.Add((Loc.F("Pod účtem: {0}", chosen.Account.Length > 0 ? chosen.Account : "LocalSystem"), true));
                lines.Add((chosen.Kind == BackupKind.Service ? Loc.T("Vznikne služba pro celý počítač. Pokračujte, jen když tento program a účet znáte.")
                    : Loc.T("Položka se bude spouštět všem uživatelům. Pokračujte, jen když tento příkaz znáte."), false));
                if (!await BackupConfirmAsync(Loc.F("Obnovit {0}?", chosen.Name), lines, Loc.T("Obnovit vybranou položku"))) return;
            }
            bool needsPassword = false;
            uint error = await Task.Run(() => NativeBackup.Restore(chosen.File, out needsPassword));
            if (error == 5 && !RunningElevated) {
                runTaskOpen = false;
                await OfferRestartElevatedAsync(Loc.F("Obnovení položky „{0}“ může provést jen správce.", chosen.Name)); return;
            }
            Note(error == 0 ? needsPassword ? Loc.F("Služba {0} je obnovená. Heslo jejího účtu nastavte znovu ve Službách Windows.", chosen.Name) : Loc.F("Obnoveno: {0}", chosen.Name)
                : error == 183 ? Loc.F("Položka {0} už existuje, obnova ji nepřepisuje. Záloha zůstala.", chosen.Name) : Loc.F("Obnovení se nepodařilo: {0}", BackupWindowsError(error)));
            if (error == 0 && view == DesktopView.Startup) await LoadStartupAsync();
        } catch (Exception error) when (error is NativeMonitorException or DllNotFoundException or EntryPointNotFoundException) {
            Note(Loc.F("Obnovení se nepodařilo: {0}", error.Message));
        } catch (System.Runtime.InteropServices.COMException) {
            Note(Loc.T("Obnovení nelze zobrazit, je otevřený jiný dialog."));
        } finally { runTaskOpen = false; }
    }
}
