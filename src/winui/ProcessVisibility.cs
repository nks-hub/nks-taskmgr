using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The rule behind "Bez systémových" in Procesy: a process is a system process when it runs in session 0, is the idle or the system
/// process, or runs under a system account. The account comes from the token, which Windows shows only for processes the user may open,
/// so a process whose token cannot be read counts as a system one only by its session.
/// </summary>
internal static class ProcessVisibility
{
    /// <summary>Session value "hidesystem".</summary>
    internal const string SessionKey = "hidesystem";

    /// <summary>The well-known SIDs of Local System, Local Service and Network Service, the per-service accounts and the virtual accounts of the window manager and the font driver host.</summary>
    internal static bool IsSystemAccount(string sid) => sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20"
        || sid.StartsWith("S-1-5-80-", StringComparison.Ordinal) || sid.StartsWith("S-1-5-90-0-", StringComparison.Ordinal) || sid.StartsWith("S-1-5-96-0-", StringComparison.Ordinal);

    /// <summary>True for the idle and system processes, for session 0 when the session is known, and for a system account.</summary>
    internal static bool IsSystem(uint pid, bool sessionKnown, uint session, string userSid) =>
        pid is 0 or 4 || sessionKnown && session == 0 || IsSystemAccount(userSid);

    internal static bool IsSystem(ProcessRow row) => IsSystem(row.Key.Pid, row.ExtraKnown, row.Extra.SessionId, row.Queried?.UserSid ?? "");

    /// <summary>Session value: "1" when system processes are hidden.</summary>
    internal static string Text(bool hidden) => hidden ? "1" : "0";

    /// <summary>Reads the session value; a missing or unknown one shows every process.</summary>
    internal static bool Parse(string? text) => text == "1";

    /// <summary>Status bar part that says how many system processes the table leaves out; empty when none or when they are shown.</summary>
    internal static string Hidden(int count) => count > 0 ? Loc.F("skryto systémových: {0}", count) : "";

    internal static unsafe void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(IsSystemAccount("S-1-5-18") && IsSystemAccount("S-1-5-19") && IsSystemAccount("S-1-5-20") && IsSystemAccount("S-1-5-80-1111111111-2222222222")
            && IsSystemAccount("S-1-5-90-0-3") && IsSystemAccount("S-1-5-96-0-3")
            && !IsSystemAccount("") && !IsSystemAccount("S-1-5-21-1111111111-2222222222-3333333333-1001") && !IsSystemAccount("S-1-5-32-544")
            && !IsSystemAccount("S-1-5-180") && !IsSystemAccount("S-1-5-9"), "A system account SID was not told from a user SID.");
        Require(IsSystem(0, false, 0, "") && IsSystem(4, false, 0, "") && IsSystem(900, true, 0, "") && !IsSystem(900, false, 0, "")
            && !IsSystem(900, true, 2, "S-1-5-21-1111111111-2222222222-3333333333-1001") && IsSystem(900, true, 2, "S-1-5-18")
            && IsSystem(900, false, 0, "S-1-5-19") && !IsSystem(900, true, 1, ""), "A process was hidden or kept for the wrong session or account.");
        Require(Parse(Text(true)) && !Parse(Text(false)) && !Parse(null) && !Parse("") && !Parse("yes")
            && !Parse(SessionState.Parse(["view=processes"]).GetValueOrDefault(SessionKey)) && Parse(SessionState.Parse(["hidesystem=1"]).GetValueOrDefault(SessionKey)),
            "The choice to hide system processes did not survive the session or an unknown value did not give the default.");
        Require(Hidden(0).Length == 0 && Hidden(3).Contains('3'), "The status bar did not count the hidden system processes.");

        using var model = new MonitorModel();
        fixed (char* first = "service.exe", second = "editor.exe", third = "helper.exe") {
            var one = WinUiChecks.Process(930010, 1000, 1); one.Name = new String16 { Data = first, Length = 11 };
            var two = WinUiChecks.Process(930011, 1001, 1); two.Name = new String16 { Data = second, Length = 10 };
            var three = WinUiChecks.Process(930012, 1002, 1); three.Name = new String16 { Data = third, Length = 10 };
            WinUiChecks.ApplyProcesses(model, one, two, three);
        }
        ProcessRow Row(uint pid) => model.Processes.Single(item => item.Key.Pid == pid);
        uint[] Visible() => model.VisibleProcesses.Select(item => item.Key.Pid).ToArray();
        Row(930010).SetQueried(new ProcessFacts.Facts(null, "", "", "", "", "", UserSid: "S-1-5-18"), null, false);
        Row(930011).SetQueried(new ProcessFacts.Facts(null, "", "", "", "", "", UserSid: "S-1-5-21-1111111111-2222222222-3333333333-1001"), null, false);
        Row(930012).SetQueried(new ProcessFacts.Facts(null, "", "", "", "", ""), null, false);
        Require(Visible().Length == 3 && model.HiddenSystemCount == 0, "Processes were hidden while the choice is off.");
        model.SetHideSystem(true);
        Require(Visible().Order().SequenceEqual([930011u, 930012u]) && model.HiddenSystemCount == 1 && model.Processes.Count == 3,
            "Hiding system processes did not leave out the process of a system account, or it dropped the process from the model.");
        model.SetQuery("service");
        Require(Visible().Length == 0 && model.HiddenSystemCount == 1, "The search brought a hidden system process back.");
        model.SetQuery("");
        model.SetHideSystem(false);
        Require(Visible().Length == 3 && model.HiddenSystemCount == 0, "Showing system processes again did not bring them back.");
    }
}
