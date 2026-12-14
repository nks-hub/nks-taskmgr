using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace NksTaskMgr.WinUI;

/// <summary>Takes files and folders dropped from Explorer. Anything else passes through untouched, without a message.</summary>
internal static class FileUsersDrop
{
    internal static void Attach(UIElement target, Action<string[]> dropped)
    {
        target.AllowDrop = true;
        target.DragOver += (_, args) => {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            // Nothing is copied or moved; a link is the closest the drag cursor can say.
            args.AcceptedOperation = (args.AllowedOperations & DataPackageOperation.Link) != 0 ? DataPackageOperation.Link : DataPackageOperation.Copy;
            if (args.DragUIOverride is { } look) { look.Caption = Loc.T("Najít, co používá soubor"); look.IsCaptionVisible = true; }
            args.Handled = true;
        };
        target.Drop += async (_, args) => {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            var paths = new List<string>();
            try {
                // The source waits for the deferral, so it is completed whatever reading the items does.
                var deferral = args.GetDeferral();
                try {
                    var items = await args.DataView.GetStorageItemsAsync();
                    // An item without a path is not on a file system (a search result, the inside of an archive).
                    for (int i = 0; i < items.Count; ++i) if (items[i].Path is { Length: > 0 } path) paths.Add(path);
                } finally { deferral.Complete(); }
                if (paths.Count > 0) dropped([.. paths]);
            } catch (Exception) {
                // Nothing awaits this handler. A source that takes its data back leaves nothing to search, and a drop
                // that cannot be used is ignored without a message.
            }
        };
    }
}

public sealed partial class MainWindow
{
    /// <summary>Opens the object search on the processes that use these files or folders.</summary>
    private void FindFileUsers(string[] paths)
    {
        if (paths.Length > 0) OpenObjectSearch().FindFileUsers(paths);
    }

    /// <summary>Ends a process the object search found, after the checks of that search.</summary>
    private async Task EndFoundProcessAsync(ProcessKey key)
    {
        if (runTaskOpen || shortcutsOpen || serviceActionBusy || userActionBusy || processActionBusy) return;
        if (CurrentObjectOwner(key) is not { } row) { Note(Loc.T("Proces už neběží.")); return; }
        await EndProcessRowAsync(row);
    }

    /// <summary>Selects the row in Procesy and starts the confirmed termination of that one process, as the row menu there does.</summary>
    private async Task EndProcessRowAsync(ProcessRow row)
    {
        if (runTaskOpen || shortcutsOpen || serviceActionBusy || userActionBusy || processActionBusy) return;
        RevealProcess(row); Activate();
        // A list shown for the first time selects the row only once it has loaded.
        for (int wait = 0; wait < 40 && !ReferenceEquals(SelectedProcess, row) && !processActionsClosed; ++wait) await Task.Delay(50);
        RefreshProcessActions();
        if (processActionsClosed || !ReferenceEquals(SelectedProcess, row) || processList.SelectedItems.Count != 1 || !processActionsButton.IsEnabled) {
            if (!processActionsClosed) Note(Loc.T("Tento proces odsud ukončit nejde."));
            return;
        }
        try { await StartProcessActionAsync(ProcessActionCommand.Terminate); }
        catch (COMException) {
            // Another dialog was open; the action reports what it could and a second dialog would fail the same way.
        }
    }

    /// <summary>
    /// Opens the details of the process and hands the finding to their own close command. Returns why nothing was
    /// offered for closing, for the window that lists the finding; null once the command has taken over.
    /// </summary>
    private async Task<string?> CloseFoundHandleAsync(ProcessKey key, FileUserHandle found)
    {
        if (CurrentObjectOwner(key) is not { } row) return Loc.T("Proces už neběží.");
        return await OpenProcessDetailsAsync(row) is { } details ? await details.CloseFoundHandleAsync(found)
            : Loc.T("Objekt pod hodnotou handle teď nejde ověřit. Handle nebyl zavřen.");
    }
}

internal sealed partial class GlobalObjectSearchView
{
    private const int MaximumHandleChoices = 25;
    private readonly FileUsersCoordinator fileUsers;
    private readonly Button find = Command(Loc.T("Najít, co používá soubor…")), end = Command(Loc.T("Ukončit proces") + "…"), closeHandle = Command(Loc.T("Zavřít handle v procesu…"));
    private readonly TextBlock partialNote = Label("");
    // Where each process of the running or last file users search stands in the list; emptied with the list.
    private readonly Dictionary<ProcessKey, int> userRows = [];
    // The paths of the last file users search, kept for its repeat command until the window closes.
    private string[] targets = [];
    // fileUsersMode lasts from the start of a file users search until an object search replaces its rows.
    private bool fileUsersMode, picking, actionBusy;
    // Why the last command on a result was refused. It stays in the status line through the updates of a running search
    // and is dropped when the next command or the next search starts.
    private string refusal = "";

    internal Func<ProcessKey, Task>? EndProcess { get; init; }
    internal Func<ProcessKey, FileUserHandle, Task<string?>>? CloseHandle { get; init; }

    private FileUser? SelectedUser => fileUsersMode ? (list.SelectedItem as GlobalObjectSearchResult)?.User : null;

    private void ConfigureFileUsers(Grid commands, ScrollViewer summary, Grid footer)
    {
        commands.ColumnDefinitions.Insert(2, new ColumnDefinition { Width = GridLength.Auto });
        commands.Children.Add(find); Grid.SetColumn(find, 2); Grid.SetColumn(status, 3);
        var choices = new MenuFlyout();
        var repeat = new MenuFlyoutItem { Text = Loc.T("Zopakovat poslední hledání") };
        foreach (var (folder, text, id) in new[] { (false, Loc.T("Soubor…"), "command-find-file-users-file"), (true, Loc.T("Složka…"), "command-find-file-users-folder") }) {
            var item = new MenuFlyoutItem { Text = text };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += async (_, _) => await PickAsync(folder);
            choices.Items.Add(item);
        }
        AutomationProperties.SetAutomationId(repeat, "command-find-file-users-repeat");
        repeat.Click += (_, _) => { if (targets.Length > 0) FindFileUsers(targets); };
        choices.Items.Add(new MenuFlyoutSeparator()); choices.Items.Add(repeat);
        choices.Opening += (_, _) => repeat.IsEnabled = targets.Length > 0;
        find.Flyout = choices;
        Identify(find, "command-find-file-users", Loc.T("Najít procesy, které používají soubor nebo složku"));
        // An elevated window gets no drop from Explorer, which runs without elevation; the hint says so before the user tries.
        ToolTipService.SetToolTip(find, MainWindow.RunningElevated ? Loc.T("Vyberte soubor nebo složku. Přetažení z Průzkumníka do okna se správcovskými právy Windows nepovolí.")
            : Loc.T("Vyberte soubor nebo složku, nebo je přetáhněte z Průzkumníka do hlavního okna."));
        if (MainWindow.RunningElevated) status.Text += " " + Loc.T("Aplikace běží jako správce, proto sem nejde přetáhnout soubor z Průzkumníka; použijte tlačítko.");
        else FileUsersDrop.Attach(layout, paths => FindFileUsers(paths));

        partialNote.TextWrapping = TextWrapping.Wrap; partialNote.IsTextSelectionEnabled = true; partialNote.Visibility = Visibility.Collapsed;
        partialNote.Foreground = Display.Brush(0xedc08b);
        Identify(partialNote, "file-users-partial-note", Loc.T("Co hledání nemohlo přečíst"));
        var texts = new StackPanel { Spacing = 4 };
        summary.Content = null; texts.Children.Add(progress); texts.Children.Add(partialNote); summary.Content = texts;

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        footer.Children.Remove(open);
        actions.Children.Add(closeHandle); actions.Children.Add(end); actions.Children.Add(open);
        footer.Children.Add(actions); Grid.SetColumn(actions, 1);
        end.Visibility = closeHandle.Visibility = Visibility.Collapsed;
        Identify(end, "file-users-end", Loc.T("Ukončit vybraný proces po potvrzení v hlavním okně"));
        Identify(closeHandle, "file-users-close-handle", Loc.T("Zavřít handle vybraného procesu po potvrzení v jeho podrobnostech"));
        end.Click += (_, _) => EndSelected();
        closeHandle.Click += (_, _) => CloseSelectedHandle(closeHandle);
        list.ContextRequested += (_, args) => ShowUserMenu(args);
    }

    /// <summary>Starts a search for the processes that use these files or folders; a search that is running gives way.</summary>
    internal async void FindFileUsers(string[] paths)
    {
        try { await FindFileUsersAsync(paths); }
        catch (Exception error) {
            // Nothing awaits this method, so a failure it let through would end the application.
            if (!closed) status.Text = Loc.F("Hledání nelze dokončit: {0}", error.Message);
        }
    }

    private async Task FindFileUsersAsync(string[] paths)
    {
        var roots = new List<string>();
        foreach (string path in paths) {
            try {
                // The worker adds the long-path prefix itself and takes plain drive and UNC paths.
                string plain = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
                string full = Path.GetFullPath(plain);
                // The root of a drive keeps its separator; any other folder is named without it.
                roots.Add(full.Length > 3 ? full.TrimEnd('\\') : full);
            } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) { }
        }
        if (closed || roots.Count == 0) return;
        if (operation is { } running) {
            running.Cancel();
            for (int wait = 0; operation is not null && wait < 100 && !closed; ++wait) await Task.Delay(50);
            if (closed) return;
            if (operation is not null) { status.Text = Loc.T("Ruším hledání…"); return; }
        }
        if (getBoot() is not { } boot) { status.Text = Loc.T("Identitu spuštění Windows zatím nelze ověřit. Počkejte na sběr dat a zkuste to znovu."); return; }
        using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); operation = current;
        targets = [.. roots]; fileUsersMode = true; refusal = "";
        results.Clear(); userRows.Clear(); lastProgress = null; dirty = false; liveLinks = true; detail.Text = Loc.T("Vyberte výsledek ze seznamu.");
        count.Text = Loc.F("{0} výsledků", 0); progress.Text = ""; ShowPartialNote([]);
        status.Text = Loc.F("Hledám, co používá {0}…", FileUsersText.Target(targets));
        UpdateAvailability();
        try { await fileUsers.SearchAsync(boot, targets, (update, token) => MarshalAsync(() => ApplyFileUsers(update), token), current.Token); }
        catch (OperationCanceledException) when (current.IsCancellationRequested || closed) {
            if (!closed) { liveLinks = false; status.Text = Loc.T("Hledání bylo zrušené; výsledky jsou neúplná historická pozorování."); }
        } finally {
            operation = null;
            if (closed) lifetime.Dispose(); else UpdateAvailability();
        }
    }

    /// <summary>Runs a change of the window on its own thread and waits for it, so updates do not queue behind a busy window.</summary>
    private async Task MarshalAsync(Action apply, CancellationToken cancellation)
    {
        if (closed) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var token = linked.Token;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = token.Register(() => done.TrySetCanceled(token));
        if (!ui.TryEnqueue(() => {
            try {
                if (!closed && !token.IsCancellationRequested) apply();
                done.TrySetResult(true);
            } catch (Exception error) { done.TrySetException(error); }
        })) { lifetime.Cancel(); return; }
        await done.Task.ConfigureAwait(false);
    }

    private void ApplyFileUsers(FileUsersUpdate update)
    {
        if (!fileUsersMode) return;
        foreach (var user in update.Changed) {
            var row = new GlobalObjectSearchResult(user, DateTimeOffset.UtcNow);
            if (userRows.TryGetValue(user.Key, out int at)) {
                // Replacing a row drops its selection, so it is given back.
                bool selected = ReferenceEquals(list.SelectedItem, results[at]);
                results[at] = row;
                if (selected) list.SelectedItem = row;
            } else { userRows.Add(user.Key, results.Count); results.Add(row); }
        }
        var outcome = update.Outcome;
        status.Text = FileUsersText.Status(outcome, results.Count, targets) + (refusal.Length > 0 ? " " + refusal : "");
        progress.Text = FileUsersText.Progress(outcome);
        if (outcome.Finished) ShowPartialNote(outcome.PartialNotes(MainWindow.RunningElevated));
        if (outcome.Cancelled) liveLinks = false;
        count.Text = Loc.F("{0} výsledků", results.Count);
        UpdateAvailability();
    }

    private void ShowPartialNote(string[] notes)
    {
        string text = string.Join(" ", notes);
        if (partialNote.Text == text) return;
        partialNote.Text = text; partialNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The note decides how far an empty result can be trusted, so a screen reader hears it when it appears.
        if (text.Length > 0) MainWindow.Announce(partialNote, AutomationLiveSetting.Polite);
    }

    /// <summary>Returns the window to the object search; rows of a file users search do not mix with its rows.</summary>
    private void LeaveFileUsers()
    {
        if (!fileUsersMode) return;
        fileUsersMode = false; userRows.Clear(); ShowPartialNote([]);
    }

    private void UpdateFileUsersAvailability()
    {
        find.IsEnabled = !picking;
        var shown = fileUsersMode ? Visibility.Visible : Visibility.Collapsed;
        if (end.Visibility != shown) end.Visibility = closeHandle.Visibility = shown;
        bool live = !actionBusy && liveLinks && SelectedUser is { } user && isCurrent(user.Key);
        end.IsEnabled = live && EndProcess is not null;
        closeHandle.IsEnabled = live && CloseHandle is not null && SelectedUser is { Handles.Length: > 0 };
        object? pauseTip = IsPaused?.Invoke() == true ? Loc.T("Sběr je pozastavený. Pokračujte tlačítkem Pokračovat (Ctrl+P).") : null;
        ToolTipService.SetToolTip(end, end.IsEnabled ? null : pauseTip); ToolTipService.SetToolTip(closeHandle, closeHandle.IsEnabled ? null : pauseTip);
    }

    /// <summary>Asks for a file or a folder and searches for the processes that use it; the command of the main window's menu.</summary>
    internal void ChooseFileUsers(bool folder) => _ = PickAsync(folder);

    private async Task PickAsync(bool folder)
    {
        if (picking || closed) return;
        picking = true; UpdateAvailability();
        try {
            // The file picker of the Windows App SDK opens the chosen file to validate it, so it never returns a file that
            // another process holds without sharing. The system dialog is asked not to validate.
            string? path = folder ? (await new FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path
                : await FilePathDialog.PickFileAsync(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id), Loc.T("Najít, co používá soubor"));
            if (!closed && path is { Length: > 0 }) FindFileUsers([path]);
        } catch (Exception error) {
            // The menu item that starts this awaits nothing else, so every failure of a picker ends here.
            if (!closed) status.Text = Loc.F("Soubor se nepodařilo vybrat: {0}", error.Message);
        } finally { picking = false; if (!closed) UpdateAvailability(); }
    }

    /// <summary>Runs a command of the main window for the selected process; one at a time, and a failure stays in the status line.</summary>
    private async void RunAction(Func<Task> action)
    {
        if (actionBusy || closed) return;
        actionBusy = true; refusal = ""; UpdateAvailability();
        try { await action(); }
        catch (Exception error) {
            if (!closed) status.Text = Loc.F("Akci se nepodařilo provést: {0}", error.Message);
        } finally { actionBusy = false; if (!closed) UpdateAvailability(); }
    }

    private void ShowSelected()
    {
        if (SelectedUser is not { } user || !liveLinks || !isCurrent(user.Key) || !openOwner(user.Key))
            status.Text = Loc.T("Historické pozorování: shodný aktuální proces není dostupný. Žádná akce nebyla provedena.");
    }

    private void EndSelected()
    {
        if (SelectedUser is { } user && EndProcess is { } run && end.IsEnabled) RunAction(() => run(user.Key));
    }

    private void CloseSelectedHandle(FrameworkElement anchor)
    {
        if (SelectedUser is not { Handles.Length: > 0 } user || CloseHandle is not { } close || !closeHandle.IsEnabled) return;
        if (user.Handles.Length == 1) { RunAction(() => CloseFoundAsync(close, user.Key, user.Handles[0])); return; }
        // A process that holds several of the searched files is asked which handle is meant.
        var menu = new MenuFlyout();
        for (int i = 0; i < Math.Min(user.Handles.Length, MaximumHandleChoices); ++i) {
            var handle = user.Handles[i];
            var item = new MenuFlyoutItem { Text = "0x" + handle.Handle.ToString("X") + " · " + GlobalObjectSearchText.Flat(handle.Display, 90) };
            AutomationProperties.SetAutomationId(item, "file-users-handle-" + i);
            item.Click += (_, _) => RunAction(() => CloseFoundAsync(close, user.Key, handle));
            menu.Items.Add(item);
        }
        menu.ShowAt(anchor);
    }

    /// <summary>Hands a finding to the close command; when the command refuses it, the reason is said here, next to the finding.</summary>
    private async Task CloseFoundAsync(Func<ProcessKey, FileUserHandle, Task<string?>> close, ProcessKey key, FileUserHandle found)
    {
        if (await close(key, found) is not { Length: > 0 } reason || closed) return;
        refusal = reason; status.Text = reason;
    }

    private void ShowUserMenu(ContextRequestedEventArgs args)
    {
        if (!fileUsersMode || args.Handled) return;
        bool pointer = args.TryGetPosition(list, out var point);
        DependencyObject? source = args.OriginalSource as DependencyObject;
        if (!pointer) {
            // The focus query throws while the window closes.
            try { source = FocusManager.GetFocusedElement(list.XamlRoot) as DependencyObject; } catch (ArgumentException) { return; }
        }
        if (ContextListSelection.FromSource(list, source, !pointer) is not GlobalObjectSearchResult { User: not null }) return;
        args.Handled = true; UpdateAvailability();
        var menu = new MenuFlyout();
        void Add(string text, string id, bool enabled, Action invoke)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => invoke();
            menu.Items.Add(item);
        }
        var anchor = list.ContainerFromItem(list.SelectedItem) as FrameworkElement ?? list;
        Add(Loc.T("Zobrazit v procesech"), "file-users-menu-show", open.IsEnabled, () => ShowSelected());
        Add(Loc.T("Ukončit proces") + "…", "file-users-menu-end", end.IsEnabled, () => EndSelected());
        Add(Loc.T("Zavřít handle v procesu…"), "file-users-menu-close-handle", closeHandle.IsEnabled, () => CloseSelectedHandle(anchor));
        if (pointer) menu.ShowAt(list, new FlyoutShowOptions { Position = point }); else menu.ShowAt(anchor);
    }
}
