using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The just-in-time debugger registered under AeDebug and the start of it for one process, as Task Manager's Debug command does:
/// the registered command line takes the process id and an event the debugger signals when it has attached.
/// </summary>
internal static partial class JitDebugger
{
    internal const string KeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AeDebug";

    /// <summary>The Debugger value of the registration for 64-bit or, with <paramref name="wow64"/>, for 32-bit processes; null when there is none or it cannot be read.</summary>
    internal static string? Registered(bool wow64)
    {
        try {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, wow64 ? RegistryView.Registry32 : RegistryView.Registry64);
            using var key = machine.OpenSubKey(KeyPath);
            return key?.GetValue("Debugger") is string { Length: > 0 } command && command.Trim().Length > 0 ? command : null;
        } catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    /// <summary>True when any debugger is registered, for either kind of process.</summary>
    internal static bool Available => Registered(false) is not null || Registered(true) is not null;

    /// <summary>
    /// The program a registered command starts: its quoted first part or, unquoted, the shortest prefix that names an existing file
    /// (with or without .exe), as CreateProcess resolves it; the text up to the first space when none exists.
    /// </summary>
    internal static string Executable(string command, Func<string, bool> exists)
    {
        string text = command.Trim();
        if (text.StartsWith('"')) {
            int end = text.IndexOf('"', 1);
            return end < 0 ? text[1..] : text[1..end];
        }
        for (int space = text.IndexOf(' '); ; space = text.IndexOf(' ', space + 1)) {
            string candidate = space < 0 ? text : text[..space];
            if (exists(candidate)) return candidate;
            if (exists(candidate + ".exe")) return candidate + ".exe";
            if (space < 0) break;
        }
        int first = text.IndexOf(' ');
        return first < 0 ? text : text[..first];
    }

    /// <summary>
    /// Fills the process id into the first "%ld" of the registered command and the event handle into the second; a further one gets zero.
    /// Null when the command has no place for the process id.
    /// </summary>
    internal static string? CommandLine(string command, uint pid, nuint eventHandle)
    {
        var parts = command.Split("%ld");
        if (parts.Length < 2) return null;
        var text = new StringBuilder(parts[0]);
        for (int i = 1; i < parts.Length; ++i) text.Append(i == 1 ? pid : i == 2 ? (ulong)eventHandle : 0ul).Append(parts[i]);
        return text.ToString();
    }

    /// <summary>
    /// A debugger of another user's program is not started from an elevated copy: it would run with administrator rights on
    /// something the signed-in user does not own. Without elevation Windows decides by the rights of the user.
    /// </summary>
    internal static bool Allowed(bool elevated, string ownSid, string targetSid)
        => !elevated || ownSid.Length > 0 && string.Equals(ownSid, targetSid, StringComparison.OrdinalIgnoreCase);

    internal static string OwnSid { get; } = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";

    /// <summary>
    /// Starts the debugger for the process; returns zero or the Windows error. The event handle is the only handle the debugger inherits, named in
    /// a handle list of the start; every other inheritable handle of this process stays out. The event is closed here.
    /// </summary>
    internal static unsafe uint Start(string command, uint pid)
    {
        var security = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Inherit = 1 };
        nint signal = CreateEvent(&security, 1, 0, null);
        if (signal == 0) return (uint)Marshal.GetLastPInvokeError();
        try {
            string? line = CommandLine(command, pid, (nuint)signal);
            if (line is null) return 87;
            var chars = (line + "\0").ToCharArray();
            nuint listSize = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref listSize);
            nint list = Marshal.AllocHGlobal((nint)listSize);
            try {
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref listSize)) return (uint)Marshal.GetLastPInvokeError();
                try {
                    nint inherited = signal;
                    if (!UpdateProcThreadAttribute(list, 0, HandleListAttribute, &inherited, (nuint)sizeof(nint), 0, 0)) return (uint)Marshal.GetLastPInvokeError();
                    var startup = new StartupInfoEx { Info = new StartupInfo { Size = (uint)sizeof(StartupInfoEx) }, AttributeList = list };
                    ProcessInformation created;
                    bool started;
                    fixed (char* buffer = chars) started = CreateProcess(null, buffer, 0, 0, 1, ExtendedStartupInfoPresent, 0, null, (StartupInfo*)&startup, &created) != 0;
                    if (!started) return (uint)Marshal.GetLastPInvokeError();
                    CloseHandle(created.Process); CloseHandle(created.Thread);
                    return 0;
                } finally { DeleteProcThreadAttributeList(list); }
            } finally { Marshal.FreeHGlobal(list); }
        } finally { CloseHandle(signal); }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const string quoted = "\"X:\\Invented Tools\\jit debugger.exe\" -p %ld -e %ld";
        Require(CommandLine(quoted, 4242, 77) == "\"X:\\Invented Tools\\jit debugger.exe\" -p 4242 -e 77"
            && CommandLine("dbg.exe -p %ld", 9, 5) == "dbg.exe -p 9" && CommandLine("dbg.exe -p %ld -e %ld -x %ld", 9, 5) == "dbg.exe -p 9 -e 5 -x 0"
            && CommandLine("dbg.exe", 9, 5) is null && CommandLine("", 9, 5) is null, "The process id and the event were not put into the debugger command.");
        Require(Executable(quoted, _ => false) == "X:\\Invented Tools\\jit debugger.exe" && Executable("  \"X:\\a.exe\" -p %ld", _ => false) == "X:\\a.exe",
            "The quoted debugger program was not found in its command.");
        Require(Executable("X:\\Invented Tools\\jit debugger.exe -p %ld", path => path == "X:\\Invented Tools\\jit debugger.exe") == "X:\\Invented Tools\\jit debugger.exe"
            && Executable("X:\\Invented Tools\\jit debugger -p %ld", path => path == "X:\\Invented Tools\\jit debugger.exe") == "X:\\Invented Tools\\jit debugger.exe"
            && Executable("X:\\Tools\\dbg -p %ld", _ => false) == "X:\\Tools\\dbg" && Executable("dbg", _ => false) == "dbg",
            "The unquoted debugger program was not found in its command.");
        Require(Allowed(false, "S-1-5-21-1", "S-1-5-21-2") && Allowed(true, "S-1-5-21-1", "s-1-5-21-1") && !Allowed(true, "S-1-5-21-1", "S-1-5-21-2")
            && !Allowed(true, "S-1-5-21-1", "") && !Allowed(true, "", ""), "An elevated copy was allowed to debug a program of another user.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public uint Length; public nint Descriptor; public int Inherit; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size; public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, Reserved2Size; public nint Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public nint AttributeList; }

    private const nuint HandleListAttribute = 0x00020002;
    private const uint ExtendedStartupInfoPresent = 0x00080000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint CreateEvent(SecurityAttributes* attributes, int manualReset, int initialState, string? name);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int CreateProcess(string? application, char* commandLine, nint processAttributes, nint threadAttributes, int inheritHandles,
        uint flags, nint environment, string? directory, StartupInfo* startup, ProcessInformation* created);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint size);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

public sealed partial class MainWindow
{
    /// <summary>"Ladit…": starts the registered just-in-time debugger for one process after a confirmation that names it.</summary>
    private async Task DebugProcessAsync(ProcessRow row)
    {
        if (processActionBusy || processActionsClosed || serviceActionBusy || runTaskOpen || shortcutsOpen) return;
        processActionBusy = true; processActionTargets = [row]; RefreshProcessActions();
        try {
            var facts = await Task.Run(() => ProcessFacts.Read(row.Key));
            if (processActionsClosed) return;
            string title = Loc.T("Ladit proces");
            string name = ActionTargetName(row);
            if (JitDebugger.Registered(facts.Machine == 0x014c) is not { } command) {
                await DebugMessageAsync(title, name, Loc.T("Pro tento druh procesu není registrovaný žádný ladicí program.")); return;
            }
            if (!JitDebugger.Allowed(RunningElevated, JitDebugger.OwnSid, facts.UserSid)) {
                await DebugMessageAsync(title, name, Loc.T("Zvýšená kopie nespustí ladicí program pro proces jiného uživatele.")); return;
            }
            if (JitDebugger.CommandLine(command, row.Key.Pid, 0) is null) {
                await DebugMessageAsync(title, name, Loc.T("Registrace ladicího programu nemá místo pro číslo procesu.")); return;
            }
            string program = JitDebugger.Executable(command, File.Exists);
            var content = new StackPanel { Spacing = 10, MinWidth = 280 };
            content.Children.Add(ActionText(Loc.F("Ladicí program se připojí k procesu {0}. Proces se může zastavit, dokud ladění neskončí.", name), 0xe9eef0));
            var shown = ActionText(Loc.F("Ladicí program: {0}", program)); shown.FontFamily = UiTypography.Mono; content.Children.Add(shown);
            var dialog = ActionDialog(title, content);
            dialog.PrimaryButtonText = Loc.T("Ladit"); dialog.CloseButtonText = Loc.T("Zrušit"); dialog.DefaultButton = ContentDialogButton.Close;
            processActionDialog = dialog;
            var choice = await dialog.ShowAsync(); processActionDialog = null;
            if (choice != ContentDialogResult.Primary || processActionsClosed) return;
            if (!model.IsCurrent(row) || row.Ended) { Note(Loc.T("Proces už neběží, ladění nebylo spuštěno.")); return; }
            uint error = JitDebugger.Start(command, row.Key.Pid);
            Note(error == 0 ? Loc.F("Ladicí program byl spuštěn pro {0}.", name)
                : Loc.F("Ladicí program se nepodařilo spustit: {0}", new System.ComponentModel.Win32Exception((int)error).Message));
        } catch (System.Runtime.InteropServices.COMException) {
            if (!processActionsClosed) Note(Loc.T("Ladění nelze zobrazit, je otevřený jiný dialog. Nic nebylo spuštěno."));
        } finally {
            processActionBusy = false; processActionTargets = []; processActionDialog = null; if (!processActionsClosed) RefreshProcessActions();
        }
    }

    private async Task DebugMessageAsync(string title, string name, string message)
    {
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(ActionText(name + "\n" + message, 0xe9eef0));
        processActionDialog = ActionDialog(title, content); await processActionDialog.ShowAsync(); processActionDialog = null;
    }
}
