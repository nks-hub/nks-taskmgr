using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

internal enum WindowCommand { Minimize, Maximize, Close }
internal enum WindowCommandResult { Posted, Gone, Denied, Failed }

/// <summary>
/// Asks a window of an application to minimize, maximize or close. The request is posted to the thread of the window and never sent,
/// so a window that does not take messages cannot hang this process; Close is WM_CLOSE, which asks the window to close itself and
/// does not end the process. A handle another process reused, or one that belongs to neither the owner nor the host of the window
/// the inventory named, is left alone.
/// </summary>
internal static partial class WindowCommands
{
    private const uint SystemCommand = 0x112, Close = 0x10;
    private const nuint Minimize = 0xF020, Maximize = 0xF030;
    private const int AccessDenied = 5;

    /// <summary>The message and its first parameter that a command posts.</summary>
    internal static (uint Message, nuint Parameter) Message(WindowCommand command) => command switch {
        WindowCommand.Minimize => (SystemCommand, Minimize),
        WindowCommand.Maximize => (SystemCommand, Maximize),
        _ => (Close, 0)
    };

    /// <summary>True when the process that owns the window now is the owner or the frame host the inventory named for it.</summary>
    internal static bool SameOwner(uint actualPid, uint ownerPid, uint? hostPid) => actualPid != 0 && (actualPid == ownerPid || hostPid is { } host && actualPid == host);

    /// <summary>Posts the command to the window of the inventory entry.</summary>
    internal static WindowCommandResult Post(ProcessApplicationInfo target, WindowCommand command)
    {
        nint window = (nint)target.Window;
        if (!IsWindow(window) || GetWindowThreadProcessId(window, out uint pid) == 0 || !SameOwner(pid, target.Owner.Pid, target.Host?.Pid)) return WindowCommandResult.Gone;
        var (message, parameter) = Message(command);
        if (PostMessage(window, message, parameter, 0)) return WindowCommandResult.Posted;
        return Marshal.GetLastPInvokeError() == AccessDenied ? WindowCommandResult.Denied : WindowCommandResult.Failed;
    }

    /// <summary>True when Windows marks the window as hung: its thread has not taken messages for five seconds.</summary>
    internal static bool Hung(ProcessApplicationInfo target) => IsHungAppWindow((nint)target.Window);

    /// <summary>The title of a window line: the window title, or a word for a window without one, followed by the hung state.</summary>
    internal static string Label(string title, bool hung) => (title.Length > 0 ? title : Loc.T("(bez názvu)")) + (hung ? " · " + Loc.T("Neodpovídá") : "");

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Message(WindowCommand.Close) == (0x10, 0) && Message(WindowCommand.Minimize) == (0x112, 0xF020) && Message(WindowCommand.Maximize) == (0x112, 0xF030),
            "A window command did not post the close message or the minimize and maximize system commands.");
        Require(SameOwner(40, 40, null) && SameOwner(50, 40, 50) && !SameOwner(60, 40, 50) && !SameOwner(60, 40, null) && !SameOwner(0, 0, null)
            && !SameOwner(40, 41, null), "A window handle that another process reused was accepted for a command.");
        Require(Label("Example", false) == "Example" && Label("Example", true).StartsWith("Example", StringComparison.Ordinal) && Label("Example", true).Length > "Example".Length
            && Label("", false).Length > 0 && Label("", true).Length > Label("", false).Length, "A window line did not carry its title and its hung state.");
        Require(Post(new ProcessApplicationInfo(0x7FFFFFF0, new(default, 40, NksTaskMgr.Native.GenerationKind.CreationTime, 1), null, "", "", "", NksTaskMgr.Native.SampleState.Unavailable,
            NksTaskMgr.Native.SampleState.Unavailable), WindowCommand.Close) == WindowCommandResult.Gone, "A command for a window that does not exist was posted.");
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindow(nint window);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsHungAppWindow(nint window);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
