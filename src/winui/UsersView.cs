using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using NksTaskMgr.Native;
using Windows.System;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    // Columns follow Task Manager (Uživatel, Stav, CPU, Paměť, Disk, Síť); ID, station and client stay in the row tooltip.
    private readonly Button usersNav = Button(Loc.T("Uživatelé"));
    private readonly Grid usersPage = new() { Visibility = Visibility.Collapsed };
    private readonly ListView usersList = new() { SelectionMode = ListViewSelectionMode.Extended, Padding = new Thickness(0) };
    private readonly GroupLines userItems = [];
    private readonly GroupTemplates groupTemplates = new();
    private Grid usersHeader = new();
    private readonly List<(Button Button, TextBlock Text)> userHeaders = [];
    private readonly TextBlock usersStatus = Label(Loc.T("Načítám relace…"), 11, 0x95a4ad);
    private readonly Button disconnectUser = Button(Loc.T("Odpojit")), logoffUser = Button(Loc.T("Odhlásit")), messageUser = Button(Loc.T("Zpráva…")),
        usersOptions = Button("⋯"), usersElevate = Button(Loc.T("Spustit jako správce"));
    private readonly ToggleMenuFlyoutItem fullAccountName = new() { Text = Loc.T("Zobrazit celý název účtu") };
    private MenuFlyoutItem connectUser = new(), switchUser = new();
    private readonly HashSet<uint> expandedSessions = [];
    private readonly Dictionary<uint, GroupLine> sessionItems = [];
    private readonly Dictionary<ProcessKey, GroupLine> userProcessItems = [];
    private readonly Dictionary<string, string> fullNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> fullNamesPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> accountSids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource?> accountPictures = new(StringComparer.OrdinalIgnoreCase);
    // Session and process rows the user selected; a process row stands for its session.
    private readonly List<GroupLine> selectedUserLines = [];
    private bool userActionBusy, updatingUserSelection;
    private int userSortColumn;
    private bool userSortDescending;

    private void BuildUsers()
    {
        usersNav.Click += (_, _) => ShowView(DesktopView.Users);
        usersPage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        usersPage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        usersPage.RowDefinitions.Add(new RowDefinition());
        var toolbar = new Grid { MinHeight = 34, Margin = new Thickness(0, 0, 0, 6), ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition()); toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        usersStatus.VerticalAlignment = VerticalAlignment.Center; usersStatus.TextTrimming = TextTrimming.CharacterEllipsis; toolbar.Children.Add(usersStatus);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        disconnectUser.Click += async (_, _) => await RunUserActionAsync(UserSessionAction.Disconnect);
        logoffUser.Click += async (_, _) => await RunUserActionAsync(UserSessionAction.Logoff);
        messageUser.Click += async (_, _) => await RunUserActionAsync(UserSessionAction.Message);
        ToolTipService.SetToolTip(disconnectUser, Loc.T("Odpojit vybraného uživatele. Jeho relace a programy dál běží."));
        ToolTipService.SetToolTip(logoffUser, Loc.T("Odhlásit vybraného uživatele. Neuložená data jeho programů se mohou ztratit."));
        ToolTipService.SetToolTip(messageUser, Loc.T("Zobrazit zprávu na ploše vybraného uživatele."));
        AutomationProperties.SetName(usersOptions, Loc.T("Další možnosti uživatelů"));
        var options = new MenuFlyout();
        options.Items.Add(ContextItem(Loc.T("Rozbalit vše"), "users-expand-all", true, () => { foreach (var session in model.Sessions) expandedSessions.Add(session.Id); RefreshUsers(); }));
        options.Items.Add(ContextItem(Loc.T("Sbalit vše"), "users-collapse-all", true, () => { expandedSessions.Clear(); RefreshUsers(); }));
        options.Items.Add(new MenuFlyoutSeparator());
        options.Items.Add(connectUser = ContextItem(Loc.T("Připojit…"), "users-connect", false, async () => await RunUserActionAsync(UserSessionAction.Connect)));
        options.Items.Add(switchUser = ContextItem(Loc.T("Přepnout uživatelský účet…"), "users-switch-user", false, async () => await RunUserActionAsync(UserSessionAction.SwitchUser)));
        options.Items.Add(new MenuFlyoutSeparator());
        fullAccountName.Click += (_, _) => RefreshUsers();
        options.Items.Add(fullAccountName);
        options.Items.Add(ContextItem(Loc.T("Spravovat uživatelské účty"), "users-accounts", true, OpenUserAccounts));
        AddCsvItem(options);
        usersOptions.Flyout = options;
        usersElevate.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(usersElevate, "users-elevate");
        ToolTipService.SetToolTip(usersElevate, Loc.T("Seznam relací Windows smí číst jen správce."));
        usersElevate.Click += async (_, _) => await OfferElevationFromViewAsync(Loc.T("Seznam relací Windows smí číst jen správce."));
        foreach (var button in new[] { usersElevate, disconnectUser, logoffUser, messageUser, usersOptions }) { button.Height = 28; actions.Children.Add(button); }
        Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        usersPage.Children.Add(toolbar);

        string ioLead = Loc.T("Součet čtení a zápisu procesů.");
        string[] tips = [
            Loc.T("Přihlášený uživatel a počet jeho procesů. Šipka nebo dvojklik rozbalí procesy."), Loc.T("Stav relace Windows."),
            Loc.T("Součet CPU procesů. ≥ označuje známou část, když některý proces nemá aktuální vzorek."),
            Loc.T("Součet pracovních sad procesů. Přesné hodnoty v MB jsou v popisku buňky."),
            ioLead + " " + ProcessNetwork.IoHelp, ProcessNetwork.Help, ""];
        usersHeader = GroupHeader(Loc.T("Uživatel"), tips, userHeaders, column => {
            userSortDescending = userSortColumn == column ? !userSortDescending : column >= 2; userSortColumn = column; RefreshUsers();
        });
        FollowSources(userHeaders, ioLead);
        // Like Task Manager's Users tab, this table has no GPU column.
        usersHeader.ColumnDefinitions[6].Width = new GridLength(0); userHeaders[6].Button.Visibility = Visibility.Collapsed;
        usersList.ContainerContentChanging += (_, args) => {
            if (!args.InRecycleQueue && args.ItemContainer.ContentTemplateRoot is Grid grid && grid.ColumnDefinitions.Count == GroupColumns.Length)
                grid.ColumnDefinitions[6].Width = new GridLength(0);
        };
        Grid.SetRow(usersHeader, 1); usersPage.Children.Add(usersHeader);

        ConfigureGroupList(usersList, userItems);
        usersList.SelectionChanged += (_, _) => { if (!updatingUserSelection) CaptureUserSelection(); };
        usersList.DoubleTapped += (_, args) => { if (LineFrom(args.OriginalSource) is { IsGroup: true } line) ToggleUserGroup(line); };
        usersList.PreviewKeyDown += (_, args) => {
            // With several rows selected the keys act on the focused one.
            var focused = ContextAncestor<ListViewItem>(FocusManager.GetFocusedElement(usersList.XamlRoot) as DependencyObject, usersList);
            if ((focused is null ? usersList.SelectedItem : usersList.ItemFromContainer(focused)) is not GroupLine { Group: uint id } selected) return;
            if (args.Key is VirtualKey.Left or VirtualKey.Right) SetSessionExpanded(id, args.Key == VirtualKey.Right);
            else if (args.Key == VirtualKey.Enter && selected.Process is { } row && model.IsCurrent(row)) RevealProcess(row);
            else if (args.Key == VirtualKey.Enter && selected.IsGroup) SetSessionExpanded(id, !expandedSessions.Contains(id));
            else return;
            args.Handled = true;
        };
        usersList.ContextRequested += (_, args) => {
            // The row under the pointer, or for the menu key and Shift+F10 the focused row; either becomes the selection.
            if (ContextRow(usersList, args) is not GroupLine { Group: uint id } line || usersList.ContainerFromItem(line) is not FrameworkElement owner) return;
            UserContextRequested(id, owner, args, line.Process);
        };
        usersList.DoubleTapped += (_, args) => { if (LineFrom(args.OriginalSource) is { Process: { } row } && model.IsCurrent(row)) RevealProcess(row); };
        AutomationProperties.SetName(usersList, Loc.T("Uživatelé a jejich procesy")); AutomationProperties.SetAutomationId(usersList, "users-list");
        Grid.SetRow(usersList, 2); usersPage.Children.Add(usersList);
        page.Children.Add(usersPage);
        model.SessionNotifications = UserSessionApi.Watch(windowHandle);
        Closed += (_, _) => { if (model.SessionNotifications) UserSessionApi.Unwatch(windowHandle); };
        RefreshUserActions();
    }

    private static GroupLine? LineFrom(object source) => (source as FrameworkElement)?.DataContext as GroupLine;

    private void ToggleUserGroup(GroupLine line)
    {
        if (line.Group is not uint id) return;
        if (!selectedUserLines.Contains(line)) { selectedUserLines.Clear(); selectedUserLines.Add(line); }
        SetSessionExpanded(id, !expandedSessions.Contains(id));
    }

    private void CaptureUserSelection()
    {
        selectedUserLines.Clear(); selectedUserLines.AddRange(usersList.SelectedItems.OfType<GroupLine>());
        RefreshUserActions();
    }

    private void ShowUsers(bool visible)
    {
        usersPage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MarkNavigation(usersNav, visible);
        model.SetSessionViewVisible(visible);
        if (!visible) return;
        heading.Text = Loc.T("Uživatelé"); heading.Visibility = Visibility.Visible;
        search.Visibility = Visibility.Collapsed;
        RefreshUsers();
    }

    /// <summary>The sessions of the selected rows in the order Windows lists them.</summary>
    private List<UserSession> SelectedUserSessions()
    {
        var ids = selectedUserLines.Select(line => (uint)line.Group).ToHashSet();
        return model.Sessions.Where(session => ids.Contains(session.Id)).ToList();
    }

    private bool UserActionEnabled(UserSessionAction action) =>
        !userActionBusy && UserSessionText.Enabled(action, SelectedUserSessions(), model.Sessions, SessionOwner.Current);

    private void RefreshUserActions()
    {
        disconnectUser.IsEnabled = UserActionEnabled(UserSessionAction.Disconnect);
        logoffUser.IsEnabled = UserActionEnabled(UserSessionAction.Logoff);
        messageUser.IsEnabled = UserActionEnabled(UserSessionAction.Message);
        connectUser.IsEnabled = UserActionEnabled(UserSessionAction.Connect);
        switchUser.IsEnabled = UserActionEnabled(UserSessionAction.SwitchUser);
    }

    /// <summary>Count with a noun in the UI language; translations are keyed by the three Czech forms joined with '|'.</summary>
    private static string Plural(int count, string one, string few, string many)
    {
        if (Loc.Language != "cs" && Loc.T(one + "|" + few + "|" + many).Split('|') is [var first, var second, var third]) (one, few, many) = (first, second, third);
        return count + " " + PluralForm(count, one, few, many);
    }

    /// <summary>Picks the singular, few or many form by the plural rule of the UI language.</summary>
    internal static string PluralForm(long count, string one, string few, string many) => Loc.Language switch {
        "en" or "de" => count == 1 ? one : many,
        "pl" => count == 1 ? one : count % 10 is >= 2 and <= 4 && count % 100 is not (>= 12 and <= 14) ? few : many,
        _ => count == 1 ? one : count is >= 2 and <= 4 ? few : many
    };

    internal static string MemoryTip(string label, ulong working, ulong privateBytes)
        => Loc.F("{0}: {1} ({2})\nSoukromá paměť: {3} ({4})", label, Display.Number(working / 1_000_000d, " MB"), Display.Bytes(working),
            Display.Number(privateBytes / 1_000_000d, " MB"), Display.Bytes(privateBytes));

    private void RefreshUsers()
    {
        var sessions = model.Sessions;
        int processes = sessions.Sum(session => session.Members);
        usersStatus.Text = model.SessionState switch {
            SampleState.First => Loc.T("Načítám relace…"),
            SampleState.Valid => Plural(sessions.Count, "relace", "relace", "relací") + " · " + Plural(processes, "proces", "procesy", "procesů"),
            SampleState.AccessDenied => Loc.T("Seznam relací Windows vyžaduje oprávnění; relace jsou odvozené jen z procesů."),
            _ => Loc.T("Seznam relací Windows je nedostupný; relace jsou odvozené jen z procesů.")
        } + (model.Stale ? Loc.T(" · údaje jsou zastaralé") : "");
        var elevate = ElevationOffer.Needed(RunningElevated, model.SessionState != SampleState.AccessDenied) ? Visibility.Visible : Visibility.Collapsed;
        if (usersElevate.Visibility != elevate) usersElevate.Visibility = elevate;
        UpdateGroupHeader(userHeaders, Loc.T("Uživatel"), userSortColumn, userSortDescending);
        var members = new Dictionary<uint, List<ProcessRow>>();
        var sessionNetwork = new Dictionary<uint, (ProcessBranchMetric Sum, int Count)>();
        // The native session total adds up the I/O counters. Rows that show storage bytes instead are added up here, so a session agrees with its processes.
        var sessionIo = model.DiskSource == ProcessDiskSource.Snapshot ? new Dictionary<uint, (ProcessBranchMetric Sum, int Count)>() : null;
        foreach (var row in model.Processes) {
            if (row.Key.Pid == 0 || !model.ProcessSessions.TryGetValue(row.Key, out uint id)) continue;
            var (sum, count) = sessionNetwork.GetValueOrDefault(id);
            sessionNetwork[id] = (sum.Add(row.Ended || row.Stale ? default : row.Network), count + 1);
            if (sessionIo is not null) {
                var (io, ioCount) = sessionIo.GetValueOrDefault(id);
                // Like the native total, a process counts when both of its rates are measured.
                bool measured = !row.Ended && !row.Stale && row.ReadIo.State == SampleState.Valid && row.WriteIo.State == SampleState.Valid;
                sessionIo[id] = (io.Add(measured ? new ProcessBranchMetric(row.ReadIo.Value + row.WriteIo.Value, 1, false) : default), ioCount + 1);
            }
            if (!expandedSessions.Contains(id)) continue;
            if (!members.TryGetValue(id, out var list)) members.Add(id, list = []);
            list.Add(row);
        }
        var groups = new List<GroupLine>();
        foreach (var session in sessions)
            groups.Add(SessionLine(session, sessionNetwork.GetValueOrDefault(session.Id), sessionIo?.GetValueOrDefault(session.Id) ?? (session.Io, session.Members)));
        groups.Sort((a, b) => GroupLine.Compare(a, b, userSortColumn, userSortDescending));
        var wanted = new List<GroupLine>();
        var liveProcesses = new HashSet<ProcessKey>();
        foreach (var group in groups) {
            wanted.Add(group);
            uint id = (uint)group.Group;
            if (!members.TryGetValue(id, out var rows)) continue;
            var lines = rows.Select(row => { liveProcesses.Add(row.Key); return UserProcessLine(id, row); }).ToList();
            lines.Sort((a, b) => GroupLine.Compare(a, b, userSortColumn, userSortDescending));
            wanted.AddRange(lines);
        }
        foreach (var id in sessionItems.Keys.Where(id => !sessions.Any(session => session.Id == id)).ToArray()) sessionItems.Remove(id);
        foreach (var key in userProcessItems.Keys.Where(key => !liveProcesses.Contains(key)).ToArray()) userProcessItems.Remove(key);
        expandedSessions.RemoveWhere(id => !sessionItems.ContainsKey(id));
        // A selected process that is gone or collapsed leaves its session selected; an ended session leaves the selection.
        var shown = new HashSet<GroupLine>(wanted);
        var keep = new List<GroupLine>();
        foreach (var line in selectedUserLines) {
            var kept = shown.Contains(line) ? line : sessionItems.GetValueOrDefault((uint)line.Group) is { } session && shown.Contains(session) ? session : null;
            if (kept is not null && !keep.Contains(kept)) keep.Add(kept);
        }
        selectedUserLines.Clear(); selectedUserLines.AddRange(keep);
        updatingUserSelection = true;
        try {
            userItems.Sync(wanted);
            // Moving a row drops its selection in the list, so the kept rows are selected again.
            var listed = usersList.SelectedItems.OfType<GroupLine>().ToList();
            if (listed.Count != keep.Count || !keep.All(listed.Contains)) {
                foreach (var line in listed) if (!keep.Contains(line)) usersList.SelectedItems.Remove(line);
                foreach (var line in keep) if (!usersList.SelectedItems.Contains(line)) usersList.SelectedItems.Add(line);
            }
        } finally { updatingUserSelection = false; }
        RefreshUserActions();
    }

    private void SetSessionExpanded(uint id, bool expanded)
    {
        if (expanded) expandedSessions.Add(id); else expandedSessions.Remove(id);
        RefreshUsers();
    }

    private GroupLine SessionLine(UserSession session, (ProcessBranchMetric Sum, int Count) network, (ProcessBranchMetric Sum, int Count) io)
    {
        if (!sessionItems.TryGetValue(session.Id, out var line)) {
            sessionItems.Add(session.Id, line = new GroupLine(session.Id, null, null) { Toggle = ToggleUserGroup });
        }
        bool expanded = expandedSessions.Contains(session.Id);
        bool showFull = fullAccountName.IsChecked;
        string name = session.User.Length > 0 ? UserSessionText.Name(session.User, session.Domain, showFull ? FullName(session) : "", showFull)
            : session.InfoState == SampleState.AccessDenied ? Loc.T("Nedostupné bez práv správce")
            : session.Id == 0 ? Loc.T("Služby systému") : session.Station.Length > 0 ? session.Station : Loc.T("Neznámý uživatel");
        string protocol = session.Protocol switch {
            SessionProtocol.Console => Loc.T("konzole"), SessionProtocol.Rdp => "RDP", SessionProtocol.Ica => "ICA",
            _ => session.InfoState == SampleState.AccessDenied ? Loc.T("nedostupné") : Loc.T("neznámé")
        };
        string state = UserSessionText.State(session.State);
        var (traffic, trafficMembers) = network;
        string account = session.User.Length == 0 ? name : UserSessionText.Account(session.User, session.Domain);
        string tip = Loc.F("{0} · relace {1} · {2}", account, session.Id, protocol) + (session.Station.Length > 0 ? Loc.F(" · stanice {0}", session.Station) : "")
            + (session.Client.Length > 0 ? Loc.F(" · klient {0}", session.Client) : "")
            + (session.InfoState == SampleState.AccessDenied ? Loc.T("\nÚdaje o uživateli této relace vyžadují oprávnění správce.") : "")
            + Loc.F("\nZnámé aktuální vzorky: CPU {0}/{3}, paměť {1}/{3}, I/O {2}/{3}.", session.Cpu.Known, session.Working.Known, io.Sum.Known, session.Members)
            + Loc.T("\n≥ označuje známou část neúplného součtu. Sdílené stránky RAM mohou být započteny opakovaně.");
        line.Set(expanded ? "⌄" : "›", UserSessionText.Title(name, session.Members), state,
            session.Cpu.Text(session.Members, false, " %"),
            session.Working.Known == 0 ? Loc.T("Měření nedostupné") : (session.Working.Known != session.Members ? "≥ " : "") + Display.Bytes(session.Working.Value),
            MemoryTip(Loc.T("Pracovní sada"), session.Working.Value, session.Private.Value),
            io.Sum.Text(session.Members, io.Count != session.Members, Display.MegaRateUnit, Display.Mega), traffic.NetworkText(trafficMembers, trafficMembers != session.Members), tip,
            Loc.F("{0}, {1}, relace {2}, {3}, {4}", name, state, session.Id, Plural(session.Members, "proces", "procesy", "procesů"), expanded ? Loc.T("rozbaleno") : Loc.T("sbaleno")));
        line.SetSort(name, session.Cpu.SortValue, session.Working.SortValue, io.Sum.SortValue, traffic.SortValue);
        line.SetPicture(AccountPicture(session));
        return line;
    }

    /// <summary>The account picture Windows shows for the session's user, or null for the generic icon; read once per account off the UI thread.</summary>
    private ImageSource? AccountPicture(UserSession session)
    {
        if (session.User.Length == 0) return null;
        string key = UserSessionText.Account(session.User, session.Domain);
        if (accountSids.TryGetValue(key, out var sid)) return sid is null ? null : accountPictures.GetValueOrDefault(sid);
        // shortcut: a picture changed while the application runs appears after a restart; reload on WM_SETTINGCHANGE if that matters.
        accountSids[key] = null;
        Load(session.User, session.Domain);
        return null;

        async void Load(string user, string domain)
        {
            var (found, bytes) = await Task.Run(() => AccountPictures.Read(user, domain, 18));
            if (found is null) return;
            if (!accountPictures.ContainsKey(found)) {
                ImageSource? picture = null;
                try { if (bytes is not null) picture = await ProcessIconView.DecodeShared(bytes); }
                catch (COMException) { }
                accountPictures[found] = picture;
            }
            accountSids[key] = found;
            if (view == DesktopView.Users) RefreshUsers();
        }
    }

    private GroupLine UserProcessLine(uint session, ProcessRow row)
    {
        if (!userProcessItems.TryGetValue(row.Key, out var line) || !ReferenceEquals(line.Process, row)) {
            userProcessItems[row.Key] = line = new GroupLine(session, row, row);
        }
        if (line.RowRevision == row.Revision) return line;
        line.RowRevision = row.Revision;
        string disk = DiskText(row, out double diskValue);
        line.Set("", row.Name + row.StatusSuffix, "", row.CpuText, Display.Bytes(row.WorkingBytes), MemoryTip(Loc.T("Pracovní sada"), row.WorkingBytes, row.PrivateBytes),
            disk, row.NetworkText, $"{row.Name} · PID {row.PidText}" + NetworkTip([row]), $"{row.Name}{row.StatusSuffix}, PID {row.PidText}");
        line.SetSort(row.Name, row.Cpu.State == SampleState.Valid ? row.Cpu.Value : -1, row.WorkingBytes,
            diskValue, row.Network.SortValue);
        return line;
    }

    private void UserContextRequested(uint id, FrameworkElement owner, ContextRequestedEventArgs args, ProcessRow? process = null)
    {
        if (args.Handled || view != DesktopView.Users) return;
        // ContextRow already selected the row, or kept the multiple selection it belongs to.
        CaptureUserSelection();
        bool expanded = expandedSessions.Contains(id);
        var menu = new MenuFlyout();
        if (process is not null) {
            menu.Items.Add(ContextItem(Loc.T("Zobrazit v procesech"), "context-user-process", model.IsCurrent(process), () => { if (model.IsCurrent(process)) RevealProcess(process); }));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        menu.Items.Add(ContextItem(Loc.T("Rozbalit"), "context-user-expand", !expanded, () => SetSessionExpanded(id, true)));
        menu.Items.Add(ContextItem(Loc.T("Sbalit"), "context-user-collapse", expanded, () => SetSessionExpanded(id, false)));
        menu.Items.Add(new MenuFlyoutSeparator());
        // Task Manager's order: Připojit, Odpojit, Odhlásit se, Odeslat zprávu, Přepnout uživatelský účet.
        foreach (var (action, text) in new[] { (UserSessionAction.Connect, Loc.T("Připojit…")), (UserSessionAction.Disconnect, Loc.T("Odpojit")),
            (UserSessionAction.Logoff, Loc.T("Odhlásit se")), (UserSessionAction.Message, Loc.T("Odeslat zprávu…")), (UserSessionAction.SwitchUser, Loc.T("Přepnout uživatelský účet…")) }) {
            menu.Items.Add(ContextItem(text, "context-user-" + action.ToString().ToLowerInvariant(), UserActionEnabled(action), async () => await RunUserActionAsync(action)));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Spravovat uživatelské účty"), "context-user-accounts", true, OpenUserAccounts));
        AddCsvItem(menu);
        ShowContextMenu(menu, owner, args);
    }

    private async Task RunUserActionAsync(UserSessionAction action)
    {
        var self = SessionOwner.Current;
        var selection = SelectedUserSessions();
        if (userActionBusy || !UserSessionText.Enabled(action, selection, model.Sessions, self)) return;
        userActionBusy = true; RefreshUserActions();
        try {
            if (action == UserSessionAction.Connect) await ConnectUserAsync(selection[0]);
            else if (action == UserSessionAction.SwitchUser) await SwitchUserAsync(selection, self);
            else await RunOnSessionsAsync(action, selection, self);
        } finally {
            userActionBusy = false; RefreshUserActions();
        }
    }

    /// <summary>True while the session id still belongs to the same account; the id may be reused by another logon while a dialog is open.</summary>
    private bool SameSession(UserSession session) => model.Sessions.Any(current => current.Id == session.Id && current.User == session.User && current.Domain == session.Domain);

    /// <summary>Disconnects, logs off or messages every selected session the action applies to, after one confirmation; several sessions get a result per session.</summary>
    private async Task RunOnSessionsAsync(UserSessionAction action, List<UserSession> selection, SessionOwner self)
    {
        var (run, skip) = UserSessionText.Plan(action, selection, self);
        bool several = selection.Count > 1;
        string title = "", text = "";
        if (action == UserSessionAction.Message) {
            if (await AskUserMessageAsync(several ? UserSessionText.Targets(run, skip) : "") is not { } message) return;
            (title, text) = message;
        } else if (!await ConfirmUserActionAsync(action, UserSessionText.Targets(run, skip))) return;
        var results = new List<string>();
        foreach (var session in run) {
            string who = UserSessionText.Who(session);
            if (!SameSession(session)) {
                if (!several) { await ShowUserActionResultAsync(Loc.T("Relace se mezitím změnila nebo skončila. Akce nebyla provedena.")); return; }
                results.Add(Loc.F("{0}: relace se mezitím změnila nebo skončila, akce nebyla provedena.", who));
                continue;
            }
            uint id = session.Id;
            int error = await Task.Run(() => UserSessionApi.Run(action, id, title, text));
            NativeFrame.InvalidateSessions();
            string account = UserSessionText.Account(session.User, session.Domain);
            if (several) results.Add(error == 0 ? Loc.F("{0}: hotovo.", who) : UserSessionText.Failure(action, account, id, error));
            else if (error == UserSessionText.AccessDenied && !RunningElevated) await OfferRestartElevatedAsync(Loc.F("Tuto akci s relací uživatele {0} může provést jen správce.", account));
            else if (error != 0) await ShowUserActionResultAsync(UserSessionText.Failure(action, account, id, error));
        }
        if (!several) return;
        results.AddRange(skip.Select(session => Loc.F("{0}: přeskočeno, pro stav {1} akce neplatí.", UserSessionText.Who(session), UserSessionText.State(session.State))));
        await ShowUserActionResultAsync(string.Join("\n", results));
    }

    /// <summary>Asks for the account's password and connects that session to this screen, like Task Manager's Connect.</summary>
    private async Task ConnectUserAsync(UserSession session)
    {
        var password = new PasswordBox { Header = Loc.T("Zadejte heslo vybraného uživatele:"), FontSize = 12 };
        AutomationProperties.SetAutomationId(password, "users-connect-password");
        var body = new StackPanel { Spacing = 12, MinWidth = 340 };
        body.Children.Add(ServiceActionText(UserSessionText.Who(session) + "\n"
            + Loc.T("Tato obrazovka nebo okno vzdálené plochy přejde do relace tohoto uživatele a vaše relace se odpojí. Vaše programy dál poběží."), 0xe9eef0));
        body.Children.Add(password);
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Připojit k relaci uživatele"), XamlRoot = root.XamlRoot, Content = body, PrimaryButtonText = Loc.T("Připojit"),
            CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary
        });
        bool confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        var secret = confirmed ? UserSessionApi.TakePassword(password) : default;
        password.Password = "";
        try {
            if (!confirmed) return;
            if (!SameSession(session)) { await ShowUserActionResultAsync(Loc.T("Relace se mezitím změnila nebo skončila. Akce nebyla provedena.")); return; }
            uint id = session.Id;
            int error = await Task.Run(() => UserSessionApi.Connect(id, secret));
            NativeFrame.InvalidateSessions();
            if (error != 0) await ShowUserActionResultAsync(UserSessionText.Failure(UserSessionAction.Connect, UserSessionText.Account(session.User, session.Domain), id, error));
        } finally { UserSessionApi.Wipe(secret); }
    }

    /// <summary>Disconnects this application's own session: on the console Windows shows its sign-in screen, a remote connection just ends.</summary>
    private async Task SwitchUserAsync(List<UserSession> selection, SessionOwner self)
    {
        if (model.Sessions.FirstOrDefault(session => session.Id == self.Session) is not { } own) return;
        string target = selection is [var chosen] && chosen.Id != self.Session && chosen.User.Length > 0 && !self.Owns(chosen)
            ? UserSessionText.Account(chosen.User, chosen.Domain) : "";
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Přepnout uživatelský účet?"), XamlRoot = root.XamlRoot, Content = ServiceActionText(UserSessionText.SwitchUserText(own.Protocol, target), 0xe9eef0),
            PrimaryButtonText = Loc.T("Přepnout uživatele"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close
        });
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        int error = await Task.Run(() => UserSessionApi.Run(UserSessionAction.SwitchUser, own.Id, "", ""));
        NativeFrame.InvalidateSessions();
        if (error != 0) await ShowUserActionResultAsync(UserSessionText.Failure(UserSessionAction.SwitchUser, UserSessionText.Account(own.User, own.Domain), own.Id, error));
    }

    private async Task<bool> ConfirmUserActionAsync(UserSessionAction action, string targets)
    {
        var (title, content, confirm) = UserSessionText.Confirmation(action);
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = title, XamlRoot = root.XamlRoot, PrimaryButtonText = confirm, CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close
        });
        dialog.Content = ServiceActionText(content.Length > 0 ? targets + "\n" + content : targets, 0xe9eef0);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<(string Title, string Text)?> AskUserMessageAsync(string recipients)
    {
        var title = new TextBox { Header = Loc.T("Nadpis zprávy:"), Text = UserSessionText.MessageTitle(Environment.UserName, DateTime.Now), FontSize = 12 };
        var text = new TextBox { Header = Loc.T("Zpráva:"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 120, FontSize = 12 };
        var body = new StackPanel { Spacing = 12, MinWidth = 340 };
        if (recipients.Length > 0) body.Children.Add(ServiceActionText(Loc.T("Příjemci:") + "\n" + recipients, 0xe9eef0));
        body.Children.Add(title); body.Children.Add(text);
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Odeslat zprávu"), XamlRoot = root.XamlRoot, Content = body, PrimaryButtonText = "OK", CloseButtonText = Loc.T("Zrušit"),
            DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false
        });
        text.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = text.Text.Length > 0;
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? (title.Text, text.Text) : null;
    }

    private async Task ShowUserActionResultAsync(string message)
    {
        await Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Uživatelé"), XamlRoot = root.XamlRoot, Content = ServiceActionText(message, 0xe9eef0), CloseButtonText = Loc.T("Zavřít"), DefaultButton = ContentDialogButton.Close
        }).ShowAsync();
    }

    private void OpenUserAccounts()
    {
        // Taskmgr.exe references only the Control Panel canonical name Microsoft.UserAccounts, no ms-settings page.
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "control.exe"), "/name Microsoft.UserAccounts") { UseShellExecute = false })?.Dispose(); }
        catch (Win32Exception error) { _ = ShowUserActionResultAsync(Loc.F("Nastavení uživatelských účtů se nepodařilo otevřít. {0}", error.Message)); }
    }

    private string FullName(UserSession session)
    {
        string key = UserSessionText.Account(session.User, session.Domain);
        if (fullNames.TryGetValue(key, out var name)) return name;
        if (fullNamesPending.Add(key)) Load(session.User, session.Domain);
        return "";

        async void Load(string user, string domain)
        {
            string value = await Task.Run(() => UserSessionApi.FullName(user, domain));
            fullNamesPending.Remove(key); fullNames[key] = value;
            if (view == DesktopView.Users) RefreshUsers();
        }
    }
}

/// <summary>WTS and account calls of the Users view. Actions run with the caller's token; there is no elevated path.</summary>
internal static unsafe partial class UserSessionApi
{
    private const uint SessionChange = 0x02B1, AllSessions = 1, IconInformation = 0x40, CurrentSession = uint.MaxValue;
    private const int NameDisplay = 3, DomainJoined = 3;
    private const nuint SubclassId = 0x4E4B5355;

    /// <summary>Subclasses the window so that WM_WTSSESSION_CHANGE invalidates the native session cache.</summary>
    internal static bool Watch(nint window)
    {
        if (!SetWindowSubclass(window, &Procedure, SubclassId, 0)) return false;
        if (WTSRegisterSessionNotification(window, AllSessions)) return true;
        RemoveWindowSubclass(window, &Procedure, SubclassId);
        return false;
    }

    internal static void Unwatch(nint window)
    {
        WTSUnRegisterSessionNotification(window);
        RemoveWindowSubclass(window, &Procedure, SubclassId);
    }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == SessionChange) NativeFrame.InvalidateSessions();
        return DefSubclassProc(window, message, wParam, lParam);
    }

    /// <summary>Returns 0 or the Win32 error. Logoff and disconnect do not wait for completion; switching the account disconnects the caller's own session.</summary>
    internal static int Run(UserSessionAction action, uint session, string title, string message)
    {
        bool done = action switch {
            UserSessionAction.Disconnect => WTSDisconnectSession(0, session, false),
            UserSessionAction.Logoff => WTSLogoffSession(0, session, false),
            UserSessionAction.SwitchUser => WTSDisconnectSession(0, CurrentSession, false),
            UserSessionAction.Message => WTSSendMessage(0, session, title, (uint)title.Length * 2, message, (uint)message.Length * 2, IconInformation, 0, out _, false),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return done ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>
    /// Copies the typed password into zeroed native memory and clears the box and the managed copy, so no string keeps it;
    /// <see cref="Wipe"/> must free it.
    /// </summary>
    internal static (nint Buffer, int Length) TakePassword(PasswordBox box)
    {
        string typed = box.Password;
        box.Password = "";
        var buffer = (char*)NativeMemory.AllocZeroed((nuint)typed.Length + 1, sizeof(char));
        typed.CopyTo(new Span<char>(buffer, typed.Length));
        // The box hands out a new, unshared string; overwriting it removes the password from the managed heap before a collection does.
        if (typed.Length > 0) fixed (char* chars = typed) new Span<char>(chars, typed.Length).Clear();
        return ((nint)buffer, typed.Length);
    }

    internal static void Wipe((nint Buffer, int Length) secret)
    {
        if (secret.Buffer == 0) return;
        NativeMemory.Clear((void*)secret.Buffer, (nuint)secret.Length * sizeof(char));
        NativeMemory.Free((void*)secret.Buffer);
    }

    /// <summary>Connects the session to the caller's own one with that account's password; returns 0 or the Win32 error.</summary>
    internal static int Connect(uint session, (nint Buffer, int Length) password) =>
        WTSConnectSession(session, CurrentSession, (char*)password.Buffer, true) ? 0 : Marshal.GetLastPInvokeError();

    /// <summary>The account's SID as text, or null when Windows does not resolve the name.</summary>
    internal static string? Sid(string user, string domain)
    {
        byte* sid = stackalloc byte[68];
        char* referenced = stackalloc char[256];
        uint sidSize = 68, referencedSize = 256;
        if (!LookupAccountName(null, UserSessionText.Account(user, domain), sid, ref sidSize, referenced, ref referencedSize, out _)
            || !ConvertSidToStringSid(sid, out nint text)) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { LocalFree(text); }
    }

    /// <summary>The account's full name, or empty when it is unknown or not readable.</summary>
    internal static string FullName(string user, string domain)
    {
        if (string.Equals(user, Environment.UserName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(domain, Environment.UserDomainName, StringComparison.OrdinalIgnoreCase)) {
            char* buffer = stackalloc char[256];
            uint size = 256;
            if (GetUserNameEx(NameDisplay, buffer, ref size) && size > 0) return new string(buffer, 0, (int)size);
        }
        // Without a server NetUserGetInfo reads only local accounts; a domain account on a joined PC is not among them.
        if (!string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) {
            if (NetGetJoinInformation(null, out nint joined, out int status) != 0) return "";
            NetApiBufferFree(joined);
            if (status == DomainJoined) return "";
        }
        if (NetUserGetInfo(null, user, 23, out nint info) != 0) return "";
        try { return Marshal.PtrToStringUni(Marshal.ReadIntPtr(info, IntPtr.Size)) ?? ""; }
        finally { NetApiBufferFree(info); }
    }

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id, nuint data);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id);
    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint window, uint flags);
    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint window);
    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSDisconnectSession(nint server, uint session, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSLogoffSession(nint server, uint session, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSSendMessageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSSendMessage(nint server, uint session, string title, uint titleBytes, string message, uint messageBytes,
        uint style, uint timeout, out uint response, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSConnectSessionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSConnectSession(uint session, uint target, char* password, [MarshalAs(UnmanagedType.Bool)] bool wait);
    [LibraryImport("advapi32.dll", EntryPoint = "LookupAccountNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupAccountName(string? system, string account, byte* sid, ref uint sidSize, char* domain, ref uint domainSize, out int use);
    [LibraryImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSidToStringSid(byte* sid, out nint text);
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
    [LibraryImport("secur32.dll", EntryPoint = "GetUserNameExW")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool GetUserNameEx(int format, char* buffer, ref uint size);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetGetJoinInformation(string? server, out nint name, out int status);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint NetUserGetInfo(string? server, string user, uint level, out nint buffer);
    [LibraryImport("netapi32.dll")]
    private static partial uint NetApiBufferFree(nint buffer);
}

/// <summary>Account pictures Windows keeps per SID under HKLM; the key and the files grant read access to Everyone.</summary>
internal static class AccountPictures
{
    private const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\";

    /// <summary>The smallest picture of at least <paramref name="pixels"/> pixels, else the largest; the values are named Image&lt;size&gt;.</summary>
    internal static string? Pick(IEnumerable<(string Name, string? Path)> values, int pixels)
    {
        string? best = null; int bestSize = 0;
        foreach (var (name, path) in values) {
            if (string.IsNullOrEmpty(path) || !name.StartsWith("Image", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size == 0) continue;
            if (best is null || (size >= pixels ? bestSize < pixels || size < bestSize : bestSize < pixels && size > bestSize)) (best, bestSize) = (path, size);
        }
        return best;
    }

    /// <summary>The account's SID and its picture file; null bytes keep the generic icon. Runs off the UI thread.</summary>
    internal static (string? Sid, byte[]? Bytes) Read(string user, string domain, int pixels)
    {
        if (UserSessionApi.Sid(user, domain) is not { } sid) return (null, null);
        try {
            using var key = Registry.LocalMachine.OpenSubKey(Root + sid);
            if (key is null || Pick(key.GetValueNames().Select(name => (name, key.GetValue(name) as string)), pixels) is not { } path || !MainWindow.LocalFile(path)) return (sid, null);
            using var file = File.OpenRead(path);
            if (file.Length is 0 or > 1_048_576) return (sid, null);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return (sid, bytes);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return (sid, null); }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        (string, string?)[] all = [("Image96", "96"), ("Image448", "448"), ("Image32", "32"), ("Image1080", "1080"), ("Image40", "40")];
        Require(Pick(all, 18) == "32" && Pick(all, 40) == "40" && Pick(all, 41) == "96" && Pick(all, 2000) == "1080", "The account picture size is not the smallest one that fits.");
        Require(Pick([("Image64", "64"), ("Image48", "48")], 18) == "48" && Pick([("ImageX", "x"), ("Image0", "0"), ("Image-5", "-5"), ("Image32", ""), ("Other", "o")], 18) is null
            && Pick([("image48", "48"), ("Image200", null)], 300) == "48", "An account picture value that is not Image<size> with a path was used.");
    }
}
