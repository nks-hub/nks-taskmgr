using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The open, save and folder dialogs of Windows that this process has on screen. Each runs on a thread of its own and answers to its
/// owner window while it goes away, so an owner that closes under an open dialog, or that blocks its thread to wait for it, takes the
/// application down. A window therefore cancels its dialogs first, keeps its message loop running until they are gone and closes then.
/// </summary>
internal static partial class SystemDialogs
{
    private const uint Command = 0x111, OwnerWindow = 4;
    private const nint CancelButton = 2;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10), Step = TimeSpan.FromMilliseconds(50);

    /// <summary>True while a dialog is open over the window, or over any window of the process when <paramref name="owner"/> is 0.</summary>
    internal static bool Any(nint owner = 0) => Find(owner).Count > 0 || owner == 0 && FilePathDialog.IsOpen;

    /// <summary>
    /// Presses Cancel in the dialogs until they are gone. False when one is still there after ten seconds, for example while it waits
    /// for a network folder; the caller then closes anyway.
    /// </summary>
    internal static async Task<bool> CancelAsync(nint owner = 0)
    {
        var clock = Stopwatch.StartNew();
        // The thread of a dialog ends a moment after its window, so the dialogs have to be gone twice in a row.
        for (int quiet = 0; quiet < 2; ) {
            if (clock.Elapsed > Limit) return false;
            var open = Find(owner);
            foreach (nint dialog in open) PostMessage(dialog, Command, CancelButton, 0);
            quiet = open.Count > 0 || owner == 0 && FilePathDialog.IsOpen ? 0 : quiet + 1;
            await Task.Delay(Step);
        }
        return true;
    }

    /// <summary>Makes a secondary window cancel its dialogs before it closes.</summary>
    internal static void Guard(Window window)
    {
        nint handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        bool waiting = false, ready = false;
        window.AppWindow.Closing += (AppWindow sender, AppWindowClosingEventArgs args) => {
            if (ready || !waiting && !Any(handle)) return;
            args.Cancel = true;
            if (waiting) return;
            waiting = true;
            _ = CloseAsync();
        };
        async Task CloseAsync() { await CancelAsync(handle); ready = true; window.Close(); }
    }

    private static List<nint> Find(nint owner)
    {
        var found = new List<nint>();
        for (nint window = FindWindowEx(0, 0, "#32770", null); window != 0; window = FindWindowEx(0, window, "#32770", null))
            if (GetWindowThreadProcessId(window, out uint pid) != 0 && pid == (uint)Environment.ProcessId && IsWindowVisible(window)
                && (owner == 0 || GetWindow(window, OwnerWindow) == owner)) found.Add(window);
        return found;
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string type, string? title);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    [LibraryImport("user32.dll")] private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wide, nint data);
}
