using System.ComponentModel;
using System.Diagnostics;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal enum UserSessionAction { Disconnect, Logoff, Message, Connect, SwitchUser }

/// <summary>The session and account this application runs in; actions treat that session differently.</summary>
internal readonly record struct SessionOwner(uint Session, string User, string Domain)
{
    internal static SessionOwner Current { get; } = Create();

    private static SessionOwner Create()
    {
        using var self = Process.GetCurrentProcess();
        return new((uint)self.SessionId, Environment.UserName, Environment.UserDomainName);
    }

    internal bool Owns(UserSession session) => session.User.Length > 0
        && string.Equals(session.User, User, StringComparison.OrdinalIgnoreCase) && string.Equals(session.Domain, Domain, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Texts and rules of the Users view, worded after the native Task Manager resources.</summary>
internal static class UserSessionText
{
    internal const int AccessDenied = 5;

    internal static string State(SessionConnectState state) => state switch {
        SessionConnectState.Active => Loc.T("Aktivní"), SessionConnectState.Connected => Loc.T("Připojeno"), SessionConnectState.ConnectQuery => Loc.T("Připojování"),
        SessionConnectState.Shadow => Loc.T("Stínový provoz"), SessionConnectState.Disconnected => Loc.T("Odpojeno"), SessionConnectState.Idle => Loc.T("Nečinná"),
        SessionConnectState.Listen => Loc.T("Naslouchá"), SessionConnectState.Reset => Loc.T("Resetována"), SessionConnectState.Down => Loc.T("Mimo provoz"),
        SessionConnectState.Init => Loc.T("Inicializace"), _ => Loc.T("Neznámý")
    };

    /// <summary>Native row title 37023 „%1 (%2!d!)“: account and process count.</summary>
    internal static string Title(string name, int processes) => $"{name} ({processes})";

    internal static string Account(string user, string domain) => domain.Length > 0 ? domain + "\\" + user : user;

    /// <summary>The user column; with the full account name it adds the account's full name when one is known.</summary>
    internal static string Name(string user, string domain, string fullName, bool showFull) =>
        !showFull ? user : fullName.Length > 0 ? $"{fullName} ({Account(user, domain)})" : Account(user, domain);

    /// <summary>
    /// Disconnect only makes sense for a session with a live connection; a message needs someone at the desktop. Connect takes over
    /// another account's signed-in session; switching the account detaches this application's own active session.
    /// </summary>
    internal static bool CanRun(UserSessionAction action, SessionConnectState state, bool own = false, bool sameAccount = false) => action switch {
        UserSessionAction.Disconnect => state is SessionConnectState.Active or SessionConnectState.Connected,
        UserSessionAction.Message => state == SessionConnectState.Active,
        UserSessionAction.Connect => !own && !sameAccount && state is SessionConnectState.Active or SessionConnectState.Disconnected,
        UserSessionAction.SwitchUser => own && state == SessionConnectState.Active,
        _ => true
    };

    /// <summary>Whether the action applies to one session; Connect needs a known account to ask its password for.</summary>
    internal static bool Applies(UserSessionAction action, UserSession session, SessionOwner self) =>
        (action != UserSessionAction.Connect || session.User.Length > 0) && CanRun(action, session.State, session.Id == self.Session, self.Owns(session));

    /// <summary>Whether a command is offered: Connect for exactly one session, Switch user whenever the own session is active, others for any applicable selected session.</summary>
    internal static bool Enabled(UserSessionAction action, IReadOnlyList<UserSession> selection, IReadOnlyList<UserSession> sessions, SessionOwner self) => action switch {
        UserSessionAction.SwitchUser => sessions.Any(session => session.Id == self.Session && Applies(action, session, self)),
        UserSessionAction.Connect => selection.Count == 1 && Applies(action, selection[0], self),
        _ => selection.Any(session => Applies(action, session, self))
    };

    /// <summary>The selected sessions the action runs on, the own session last so the rest still run, and those it skips.</summary>
    internal static (List<UserSession> Run, List<UserSession> Skip) Plan(UserSessionAction action, IEnumerable<UserSession> selection, SessionOwner self)
    {
        var run = new List<UserSession>(); var skip = new List<UserSession>();
        foreach (var session in selection) (Applies(action, session, self) ? run : skip).Add(session);
        return (run.OrderBy(session => session.Id == self.Session).ToList(), skip);
    }

    /// <summary>Account and session id as the confirmations and results name a session.</summary>
    internal static string Who(UserSession session) => Loc.F("{0}, relace {1}", Account(session.User, session.Domain), session.Id);

    /// <summary>The sessions a confirmation lists, one per line, and those it will skip with their state.</summary>
    internal static string Targets(IEnumerable<UserSession> run, IReadOnlyCollection<UserSession> skip) => string.Join("\n", run.Select(Who))
        + (skip.Count == 0 ? "" : "\n" + Loc.F("Přeskočí se, pro jejich stav akce neplatí: {0}", string.Join("; ", skip.Select(session => $"{Who(session)} ({State(session.State)})"))));

    /// <summary>Native 37220 „Zpráva od %1 – %2“.</summary>
    internal static string MessageTitle(string sender, DateTime time) => Loc.F("Zpráva od {0} – {1:g}", sender, time);

    /// <summary>Title, explanation and confirm button of the native confirmation dialogs.</summary>
    internal static (string Title, string Content, string Confirm) Confirmation(UserSessionAction action) => action == UserSessionAction.Disconnect
        ? (Loc.T("Opravdu chcete odpojit vybrané uživatele?"), "", Loc.T("Odpojit uživatele"))
        : (Loc.T("Chcete pokračovat?"), Loc.T("Pokud odhlásíte uživatele, může dojít ke ztrátě jeho neuložených dat."), Loc.T("Odhlásit uživatele"));

    /// <summary>What switching the account does: the console shows the Windows sign-in screen, a remote session only loses its connection.</summary>
    internal static string SwitchUserText(SessionProtocol protocol, string target) => protocol == SessionProtocol.Console
        ? Loc.T("Tato relace se odpojí a Windows zobrazí přihlašovací obrazovku, kde zvolíte účet. Vaše programy včetně NKS Task Manageru dál poběží a po novém přihlášení k tomuto účtu se k nim vrátíte.")
            + (target.Length > 0 ? " " + Loc.F("Zvolte tam účet {0}.", target) : "")
        : Loc.T("Toto připojení ke vzdálené ploše se ukončí a relace zůstane spuštěná ve stavu Odpojeno. Přihlašovací obrazovka se v okně vzdálené plochy neukáže, jiný účet zvolíte při novém připojení. Vaše programy dál poběží.");

    /// <summary>
    /// Native 37214 and 37221; access denied adds 37245 and the meaning of 37244. Connect keeps the Windows text, because a wrong
    /// password or a missing connect permission is not solved by running as administrator.
    /// </summary>
    internal static string Failure(UserSessionAction action, string user, uint session, int error)
    {
        string head = action switch {
            UserSessionAction.Disconnect => Loc.F("Uživatele {0} (id relace={1}) se nepodařilo odpojit.", user, session),
            UserSessionAction.Logoff => Loc.F("Uživatele {0} (id relace={1}) se nepodařilo odhlásit.", user, session),
            UserSessionAction.Connect => Loc.F("K relaci uživatele {0} (id relace={1}) se nepodařilo připojit.", user, session),
            UserSessionAction.SwitchUser => Loc.T("Uživatelský účet se nepodařilo přepnout."),
            _ => Loc.F("Zprávu uživateli (SessionId={0}) nelze odeslat.", session)
        };
        return head + "\n" + (error == AccessDenied && action != UserSessionAction.Connect
            ? Loc.T("Přístup byl odepřen. K dokončení této úlohy potřebujete oprávnění správce. Zavřete NKS Task Manager, pak ho spusťte znovu jako správce a zkuste to znovu.")
            : $"Windows {error} (0x{error:X8}): {new Win32Exception(error).Message}");
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        // Loc.T is the identity in Czech, so these still pin the native Czech wording there.
        Require(State(SessionConnectState.Shadow) == Loc.T("Stínový provoz") && State(SessionConnectState.Disconnected) == Loc.T("Odpojeno")
            && State((SessionConnectState)99) == Loc.T("Neznámý"), "A session state lost its native wording.");
        Require(Title("jana", 12) == "jana (12)", "The row title does not follow „%1 (%2)“.");
        Require(Name("jan", "PC", "Jan Novák", false) == "jan" && Name("jan", "PC", "Jan Novák", true) == "Jan Novák (PC\\jan)"
            && Name("jan", "PC", "", true) == "PC\\jan" && Name("jan", "", "", true) == "jan", "The full account name toggle is wrong.");
        Require(CanRun(UserSessionAction.Disconnect, SessionConnectState.Active) && CanRun(UserSessionAction.Disconnect, SessionConnectState.Connected)
            && !CanRun(UserSessionAction.Disconnect, SessionConnectState.Disconnected) && !CanRun(UserSessionAction.Disconnect, SessionConnectState.Unknown),
            "Disconnect is offered outside Active and Connected.");
        Require(CanRun(UserSessionAction.Logoff, SessionConnectState.Disconnected) && !CanRun(UserSessionAction.Message, SessionConnectState.Disconnected),
            "Log off or message availability is wrong.");
        var sent = new DateTime(2026, 11, 4, 9, 5, 0);
        Require(MessageTitle("jana", sent) == Loc.F("Zpráva od {0} – {1:g}", "jana", sent)
            && (Loc.Language != "cs" || MessageTitle("jana", sent).StartsWith("Zpráva od jana – ", StringComparison.Ordinal)), "The message title lost its native format.");
        Require(Confirmation(UserSessionAction.Disconnect) == (Loc.T("Opravdu chcete odpojit vybrané uživatele?"), "", Loc.T("Odpojit uživatele"))
            && Confirmation(UserSessionAction.Logoff).Confirm == Loc.T("Odhlásit uživatele"), "A confirmation text changed.");
        string denied = Failure(UserSessionAction.Disconnect, "PC\\jan", 3, AccessDenied);
        Require(denied == Loc.F("Uživatele {0} (id relace={1}) se nepodařilo odpojit.", "PC\\jan", 3) + "\n"
            + Loc.T("Přístup byl odepřen. K dokončení této úlohy potřebujete oprávnění správce. Zavřete NKS Task Manager, pak ho spusťte znovu jako správce a zkuste to znovu.")
            && (Loc.Language != "cs" || denied.StartsWith("Uživatele PC\\jan (id relace=3) se nepodařilo odpojit.\nPřístup byl odepřen.", StringComparison.Ordinal)
                && denied.Contains("jako správce", StringComparison.Ordinal)), "Access denied lost the native wording.");
        Require(Failure(UserSessionAction.Message, "x", 7, 1).StartsWith(Loc.F("Zprávu uživateli (SessionId={0}) nelze odeslat.", 7) + "\nWindows 1 (0x00000001)", StringComparison.Ordinal),
            "The message failure text changed.");
        Require(Failure(UserSessionAction.Connect, "PC\\jana", 3, AccessDenied).EndsWith("\nWindows 5 (0x00000005): " + new Win32Exception(AccessDenied).Message, StringComparison.Ordinal)
            && Failure(UserSessionAction.Connect, "PC\\jana", 3, 1326).Contains("Windows 1326 (0x0000052E)", StringComparison.Ordinal), "A connect failure lost the Windows text.");

        var self = new SessionOwner(9, "testing", "PC");
        static UserSession Session(uint id, SessionConnectState state, string user) =>
            new(id, state, SessionProtocol.Rdp, SampleState.Valid, user, user.Length > 0 ? "PC" : "", "", "", 1, default, default, default, default);
        var own = Session(9, SessionConnectState.Active, "testing");
        var away = Session(3, SessionConnectState.Disconnected, "jana");
        var busy = Session(5, SessionConnectState.Active, "petr");
        var twin = Session(11, SessionConnectState.Active, "TESTING");
        var unknown = Session(7, SessionConnectState.Disconnected, "");
        Require(Applies(UserSessionAction.Connect, away, self) && Applies(UserSessionAction.Connect, busy, self) && !Applies(UserSessionAction.Connect, own, self)
            && !Applies(UserSessionAction.Connect, twin, self) && !Applies(UserSessionAction.Connect, unknown, self)
            && !Applies(UserSessionAction.Connect, Session(4, SessionConnectState.Connected, "eva"), self)
            && !Applies(UserSessionAction.Connect, Session(4, SessionConnectState.Listen, "eva"), self), "Connect is offered outside another account's active or disconnected session.");
        Require(Enabled(UserSessionAction.Connect, [away], [own, away], self) && !Enabled(UserSessionAction.Connect, [away, busy], [own, away, busy], self)
            && !Enabled(UserSessionAction.Connect, [], [own, away], self), "Connect is not limited to one selected session.");
        Require(Enabled(UserSessionAction.SwitchUser, [], [own, away], self) && Enabled(UserSessionAction.SwitchUser, [away, busy], [own, away, busy], self)
            && !Enabled(UserSessionAction.SwitchUser, [own], [own with { State = SessionConnectState.Disconnected }], self)
            && !Enabled(UserSessionAction.SwitchUser, [away], [away], self), "Switch user does not follow the own active session.");
        Require(Enabled(UserSessionAction.Disconnect, [away, busy], [own, away, busy], self) && !Enabled(UserSessionAction.Disconnect, [away, unknown], [away, unknown], self)
            && Enabled(UserSessionAction.Logoff, [away, unknown], [away, unknown], self) && !Enabled(UserSessionAction.Message, [], [own], self),
            "A multiple selection enables the wrong actions.");
        var (run, skip) = Plan(UserSessionAction.Logoff, [own, away, busy], self);
        Require(run.Select(session => session.Id).SequenceEqual([3u, 5u, 9u]) && skip.Count == 0, "Log off of several sessions does not end with the own session.");
        (run, skip) = Plan(UserSessionAction.Disconnect, [own, away, busy], self);
        Require(run.Select(session => session.Id).SequenceEqual([5u, 9u]) && skip.Single() == away, "Disconnect of several sessions did not skip the disconnected one.");
        (run, skip) = Plan(UserSessionAction.Message, [away], self);
        Require(run.Count == 0 && skip.Single() == away, "A message was planned for a disconnected session.");
        Require(Who(away) == Loc.F("{0}, relace {1}", "PC\\jana", 3) && Targets([away], []) == Who(away)
            && Targets([busy, own], [away]) == Who(busy) + "\n" + Who(own) + "\n" + Loc.F("Přeskočí se, pro jejich stav akce neplatí: {0}", Who(away) + " (" + State(away.State) + ")"),
            "A confirmation lists the sessions differently.");
        Require(SwitchUserText(SessionProtocol.Console, "PC\\jana").EndsWith(" " + Loc.F("Zvolte tam účet {0}.", "PC\\jana"), StringComparison.Ordinal)
            && !SwitchUserText(SessionProtocol.Rdp, "PC\\jana").Contains("PC\\jana", StringComparison.Ordinal)
            && SwitchUserText(SessionProtocol.Rdp, "") != SwitchUserText(SessionProtocol.Console, ""), "Switch user does not tell the console from a remote session.");
        AccountPictures.Check();
    }
}
