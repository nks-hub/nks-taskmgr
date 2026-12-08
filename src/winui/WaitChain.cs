using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Wait chain traversal (WCT) like Task Manager's Analyze wait chain: for every thread of a process the chain of objects
/// it waits on and the threads, possibly in other processes, that own them.
/// </summary>
internal static partial class WaitChain
{
    internal sealed record Link(string Object, uint Pid, uint Thread);
    internal sealed record Blocked(uint Thread, IReadOnlyList<Link> Chain, bool Cycle);
    internal sealed record Result(int Threads, IReadOnlyList<Blocked> Waiting, int Denied);

    [StructLayout(LayoutKind.Explicit, Size = 280)]
    internal unsafe struct Node
    {
        [FieldOffset(0)] public uint ObjectType;
        [FieldOffset(4)] public uint ObjectStatus;
        [FieldOffset(8)] public fixed char ObjectName[128];
        [FieldOffset(8)] public uint ProcessId;
        [FieldOffset(12)] public uint ThreadId;
    }

    private const uint ThreadType = 8, StatusBlocked = 3, StatusNoAccess = 1;
    // Out-of-process, critical section and network I/O analysis; COM analysis would need COM callbacks registered first.
    private const uint Flags = 0x1 | 0x4 | 0x8;

    internal static unsafe Result Analyze(uint pid)
    {
        using var process = System.Diagnostics.Process.GetProcessById((int)pid);
        var threads = process.Threads.Cast<System.Diagnostics.ProcessThread>().Select(thread => (uint)thread.Id).ToArray();
        nint session = OpenThreadWaitChainSession(0, 0);
        if (session == 0) throw new System.ComponentModel.Win32Exception();
        var waiting = new List<Blocked>(); int denied = 0;
        try {
            var nodes = new Node[16];
            fixed (Node* buffer = nodes) {
                foreach (uint thread in threads) {
                    uint count = (uint)nodes.Length;
                    if (!GetThreadWaitChain(session, 0, Flags, thread, ref count, buffer, out int cycle)) {
                        if (Marshal.GetLastPInvokeError() == 5) ++denied;
                        continue;
                    }
                    count = Math.Min(count, (uint)nodes.Length);
                    if (count >= 1 && buffer[0].ObjectStatus == StatusNoAccess) ++denied;
                    if (count < 2 || buffer[0].ObjectStatus != StatusBlocked) continue;
                    var chain = new List<Link>();
                    for (int i = 1; i < count; ++i) {
                        if (buffer[i].ObjectType == ThreadType) { chain.Add(new("", buffer[i].ProcessId, buffer[i].ThreadId)); continue; }
                        var name = new ReadOnlySpan<char>(buffer[i].ObjectName, 128);
                        int end = name.IndexOf('\0');
                        chain.Add(new(ObjectText(buffer[i].ObjectType, (end < 0 ? name : name[..end]).ToString()), 0, 0));
                    }
                    waiting.Add(new(thread, chain, cycle != 0));
                }
            }
        } finally { CloseThreadWaitChainSession(session); }
        return new(threads.Length, waiting, denied);
    }

    private static string ObjectText(uint type, string name)
    {
        string text = type switch {
            1 => Loc.T("kritická sekce"), 2 => Loc.T("odeslání zprávy oknu"), 3 => Loc.T("mutex"), 4 => Loc.T("volání ALPC"),
            5 => Loc.T("volání COM"), 6 => Loc.T("čekání na vlákno"), 7 => Loc.T("čekání na proces"), 9 => Loc.T("aktivace COM"),
            11 => Loc.T("síťová operace"), 12 => Loc.T("operace se sdílenou složkou"), _ => Loc.T("neznámý objekt")
        };
        return name.Length > 0 ? text + " „" + name + "“" : text;
    }

    /// <summary>Processes other than the analysed one that own something its threads wait for.</summary>
    internal static uint[] BlockingProcesses(Result result, uint pid) =>
        result.Waiting.SelectMany(item => item.Chain).Where(link => link.Pid != 0 && link.Pid != pid).Select(link => link.Pid).Distinct().ToArray();

    internal static void Check()
    {
        if (Marshal.SizeOf<Node>() != 280) throw new InvalidOperationException("WAITCHAIN_NODE_INFO layout changed.");
        var self = Analyze((uint)Environment.ProcessId);
        if (self.Threads == 0 || self.Waiting.Any(item => item.Chain.Count == 0)) throw new InvalidOperationException("Wait chain of the own process was not read.");
        var synthetic = new Result(2, [
            new(1, [new("", 7, 70), new("mutex", 0, 0), new("", 7, 71), new("", 5, 50)], false),
            new(2, [new("", 5, 51)], false)], 0);
        if (!BlockingProcesses(synthetic, 5).SequenceEqual([7u]) || BlockingProcesses(new(0, [], 0), 5).Length != 0)
            throw new InvalidOperationException("Blocking processes were not taken from the wait chains.");
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial nint OpenThreadWaitChainSession(uint flags, nint callback);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetThreadWaitChain(nint session, nint context, uint flags, uint thread, ref uint count, Node* nodes, out int cycle);

    [LibraryImport("advapi32.dll")]
    private static partial void CloseThreadWaitChainSession(nint session);
}

public sealed partial class MainWindow
{
    private async Task AnalyzeWaitChainAsync(ProcessRow row)
    {
        if (processActionBusy || serviceActionBusy || runTaskOpen || shortcutsOpen || userActionBusy || replacementBusy || exporting || !model.IsCurrent(row)) return;
        processActionBusy = true; RefreshProcessActions();
        try {
            WaitChain.Result result;
            try { result = await Task.Run(() => WaitChain.Analyze(row.Key.Pid)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                Note(Loc.F("Řetězec čekání nelze zjistit: {0}", error.Message)); return;
            }
            if (!model.IsCurrent(row)) { Note(Loc.T("Proces mezitím skončil.")); return; }
            string Name(uint pid) => model.Processes.FirstOrDefault(process => process.Key.Pid == pid && !process.Ended)?.Name ?? Loc.T("neznámý proces");
            var lines = new List<string>();
            foreach (var item in result.Waiting.Take(20)) {
                var parts = item.Chain.Select(link => link.Pid == 0 ? link.Object
                    : link.Pid == row.Key.Pid ? Loc.F("vlákno {0} téhož procesu", link.Thread) : Loc.F("{0} (PID {1}), vlákno {2}", Name(link.Pid), link.Pid, link.Thread));
                lines.Add(Loc.F("Vlákno {0} čeká: {1}", item.Thread, string.Join(" → ", parts)) + (item.Cycle ? Loc.T(" · vzájemné zablokování") : ""));
            }
            if (result.Waiting.Count > 20) lines.Add(Loc.F("… a dalších {0} vláken", result.Waiting.Count - 20));
            uint[] blocking = WaitChain.BlockingProcesses(result, row.Key.Pid);
            string summary = blocking.Length > 0
                ? Loc.F("{0} čeká na jiný proces: {1}.", row.Name, string.Join(", ", blocking.Select(pid => Name(pid) + " (PID " + pid + ")")))
                : result.Waiting.Count > 0 ? Loc.F("{0} nečeká na jiný proces; čekající vlákna jsou uvedena níže.", row.Name)
                : Loc.F("Žádné ze {0} vláken procesu {1} není zablokované.", result.Threads, row.Name);
            if (result.Denied > 0) summary += "\n" + Loc.F("U {0} vláken Windows odepřel přístup; bez práv správce nemusí být řetězec úplný.", result.Denied);
            var text = Label(summary + (lines.Count > 0 ? "\n\n" + string.Join("\n", lines) : ""), 13, 0xe9eef0);
            text.TextWrapping = TextWrapping.Wrap; text.IsTextSelectionEnabled = true;
            var dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.F("Řetězec čekání: {0}", row.Name), XamlRoot = root.XamlRoot,
                Content = new ScrollViewer { Content = text, MaxHeight = 420 },
                CloseButtonText = Loc.T("Zavřít"), DefaultButton = ContentDialogButton.Close
            });
            if (blocking.Length > 0) dialog.PrimaryButtonText = Loc.F("Zobrazit {0}", Name(blocking[0]));
            ContentDialogResult choice;
            // Only one ContentDialog may be open; another one opened during the analysis leaves the result in the status line.
            try { choice = await dialog.ShowAsync(); } catch (COMException) { Note(summary); return; }
            if (choice == ContentDialogResult.Primary
                && model.Processes.FirstOrDefault(process => process.Key.Pid == blocking[0] && model.IsCurrent(process)) is { } owner) {
                ShowView(DesktopView.Processes); RevealProcess(owner);
            }
        } finally { processActionBusy = false; RefreshProcessActions(); }
    }
}
