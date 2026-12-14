using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

/// <summary>The "Najít proces podle okna" command in the menu of the object search button.</summary>
public sealed partial class MainWindow
{
    private void ConfigureWindowFinder()
    {
        globalObjectSearchButton.Flyout = ObjectSearchMenu();
        Closed += (_, _) => WindowFinder.Cancel();
    }

    private MenuFlyout ObjectSearchMenu()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(ContextItem(Loc.T("Hledat otevřené objekty…"), "context-object-search", true, () => OpenObjectSearch()));
        menu.Items.Add(ContextItem(Loc.T("Najít proces podle okna"), "context-find-by-window", true, StartWindowFinder));
        menu.Items.Add(ContextItem(Loc.T("Najít, co používá soubor…"), "context-find-file-users", true, () => OpenObjectSearch().ChooseFileUsers(false)));
        menu.Items.Add(ContextItem(Loc.T("Najít, co používá složku…"), "context-find-folder-users", true, () => OpenObjectSearch().ChooseFileUsers(true)));
        return menu;
    }

    private void StartWindowFinder()
    {
        if (WindowFinder.Active) return;
        // The menu is still closing when its item is invoked; the finder takes the focus after it.
        DispatcherQueue.TryEnqueue(() => {
            if (WindowFinder.Active) return;
            if (!WindowFinder.Start(DispatcherQueue, FoundWindowProcess, EndWindowFinder)) { Note(Loc.T("Hledání podle okna se nepodařilo spustit.")); return; }
            Note(Loc.T("Klikněte na okno, jehož proces hledáte. Esc nebo pravé tlačítko hledání zruší."));
            footerNoteUntil = Environment.TickCount64 + 120_000;
        });
    }

    private void EndWindowFinder() { footerNoteUntil = 0; nextSecondTick = 0; }

    private void FoundWindowProcess(uint pid, nint window)
    {
        EndWindowFinder();
        var row = model.Processes.FirstOrDefault(item => item.Key.Pid == pid && !item.Ended);
        if (IsIconic(windowHandle)) ShowWindow(windowHandle, 9);
        Activate(); SetForegroundWindow(windowHandle);
        if (row is null) { Note(Loc.T("Proces tohoto okna už neběží nebo není v seznamu.")); return; }
        RevealProcess(row);
        Note(Loc.F("Okno patří procesu {0} (PID {1}).", row.Name, row.PidText));
    }
}
