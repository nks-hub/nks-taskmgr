using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

/// <summary>The commands of a window line under an application in Aplikace: switch to, minimize, maximize and close.</summary>
public sealed partial class MainWindow
{
    private MenuFlyout WindowContextMenu(ProcessApplicationInfo window)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(ContextItem(Loc.T("Přepnout na"), "context-window-switch", true, () => SwitchToWindow(window)));
        menu.Items.Add(ContextItem(Loc.T("Minimalizovat"), "context-window-minimize", true, () => PostWindowCommand(window, WindowCommand.Minimize)));
        menu.Items.Add(ContextItem(Loc.T("Maximalizovat"), "context-window-maximize", true, () => PostWindowCommand(window, WindowCommand.Maximize)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Zavřít okno"), "context-window-close", true, () => PostWindowCommand(window, WindowCommand.Close)));
        return menu;
    }

    private void PostWindowCommand(ProcessApplicationInfo window, WindowCommand command)
    {
        switch (WindowCommands.Post(window, command)) {
            case WindowCommandResult.Posted:
                if (command == WindowCommand.Close) Note(Loc.T("Okno bylo požádáno o zavření. Proces tím nekončí."));
                break;
            case WindowCommandResult.Gone: Note(Loc.T("Okno aplikace už neexistuje.")); break;
            case WindowCommandResult.Denied: Note(Loc.T("Okno patří procesu s vyššími právy, příkaz mu nelze poslat.")); break;
            default: Note(Loc.T("Příkaz se nepodařilo poslat oknu.")); break;
        }
    }

    /// <summary>Keys on a window line: Enter switches to the window, Ctrl+C copies its title, and Delete does nothing, because it would end the application's process.</summary>
    private bool WindowLineKey(ProcessApplicationInfo window, Windows.System.VirtualKey key, bool control)
    {
        if (key == Windows.System.VirtualKey.Enter && !control) SwitchToWindow(window);
        else if (key == Windows.System.VirtualKey.C && control && appsList.SelectedItem is GroupLine line) CopyText(line.Title);
        else if (key == Windows.System.VirtualKey.Delete && !control) Note(Loc.T("Delete ukončuje proces. Okno zavřete v jeho nabídce příkazem Zavřít okno."));
        else return false;
        return true;
    }
}
