using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.UI.Dispatching;

namespace NksTaskMgr.WinUI;

/// <param name="Independent">True for QA and diagnostic launches, which never join the single GUI instance.</param>
/// <param name="View">Requested start view, or null for the default.</param>
/// <param name="Hidden">True for a background start: the window stays unshown and the notification area icon brings it up.</param>
/// <param name="Quit">True for a launch that only asks the running copy of this executable to close.</param>
internal readonly record struct LaunchRequest(bool Independent, DesktopView? View, bool Hidden = false, bool Quit = false);

internal static class LaunchArguments
{
    // Keep in sync with the QA and diagnostic switches read in App and MainWindow.
    private static readonly string[] IndependentPrefixes = ["--smoke=", "--bench-sort", "--check-", "--profile-ticks=", "--diagnose-gaps"];

    // Measurement switches that leave the launch itself alone: the measured copy joins the single instance and starts hidden like any other.
    private static readonly string[] PassivePrefixes = ["--perf-"];

    /// <summary>Starts without showing the window; the start after sign-in passes it.</summary>
    internal const string HiddenSwitch = "--hidden";

    /// <summary>Closes the running copy of this executable and opens nothing; Setup and the uninstaller pass it before they touch the files.</summary>
    internal const string QuitSwitch = "--quit";

    /// <summary>The command line this process honors; every reader of switches uses this instead of the raw arguments.</summary>
    internal static string[] Current { get; } = Filter(Environment.GetCommandLineArgs(), IsElevated());

    /// <summary>
    /// Drops everything from a taskmgr.exe path onward, because Image File Execution Options passes the arguments of
    /// whoever started Task Manager. In an elevated process it also drops every QA and diagnostic switch: taskmgr.exe
    /// auto-elevates, so a standard user could otherwise choose the files an administrator instance writes.
    /// </summary>
    internal static string[] Filter(string[] args, bool elevated)
    {
        var kept = new List<string>(args.Length);
        for (int i = 0; i < args.Length; ++i) {
            if (i > 0 && string.Equals(Path.GetFileName(args[i]), "taskmgr.exe", StringComparison.OrdinalIgnoreCase)) {
                // Windows Settings opens Task Manager with /startup to show the startup apps; that one request is kept as a view.
                if (args.Skip(i + 1).Any(arg => string.Equals(arg, "/startup", StringComparison.OrdinalIgnoreCase))) kept.Add("--view=startup");
                break;
            }
            if (i > 0 && elevated && (IndependentPrefixes.Any(prefix => args[i].StartsWith(prefix, StringComparison.Ordinal)) || PassivePrefixes.Any(prefix => args[i].StartsWith(prefix, StringComparison.Ordinal)))) continue;
            kept.Add(args[i]);
        }
        return [.. kept];
    }

    /// <summary>The value of the first <paramref name="prefix"/> switch, or null.</summary>
    internal static string? Value(string[] args, string prefix) =>
        args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Parses the process command line (element 0 is the image). When Image File Execution Options starts the app,
    /// element 1 is the original Task Manager path and everything after it belongs to Task Manager and is ignored.
    /// Unrecognized arguments are ignored.
    /// </summary>
    internal static LaunchRequest Parse(string[] args)
    {
        bool independent = false, hidden = false, quit = false;
        DesktopView? view = null;
        for (int i = 1; i < args.Length; ++i) {
            string arg = args[i];
            if (i == 1 && string.Equals(Path.GetFileName(arg), "taskmgr.exe", StringComparison.OrdinalIgnoreCase)) break;
            if (arg.StartsWith("--view=", StringComparison.OrdinalIgnoreCase))
                view ??= ViewFromName(arg[7..]);
            else if (string.Equals(arg, HiddenSwitch, StringComparison.OrdinalIgnoreCase)) hidden = true;
            else if (string.Equals(arg, QuitSwitch, StringComparison.OrdinalIgnoreCase)) quit = true;
            else if (IndependentPrefixes.Any(prefix => arg.StartsWith(prefix, StringComparison.Ordinal))) independent = true;
        }
        // A QA or diagnostic run drives the window, so it never starts hidden and never closes another copy.
        return new LaunchRequest(independent, view, hidden && !independent && !quit, quit && !independent);
    }

    internal static DesktopView? ViewFromName(string name) => name.ToLowerInvariant() switch {
        "services" => DesktopView.Services, "applications" => DesktopView.Applications, "processes" => DesktopView.Processes, "users" => DesktopView.Users,
        "startup" => DesktopView.Startup, "hardware" => DesktopView.Hardware, "performance" => DesktopView.Performance, "apphistory" => DesktopView.AppHistory,
        "connections" => DesktopView.Connections, _ => null };

    /// <summary>The --view= and session name of a view; <see cref="ViewFromName"/> reads it back.</summary>
    internal static string ViewName(DesktopView view) => view switch {
        DesktopView.Services => "services", DesktopView.Applications => "applications", DesktopView.Processes => "processes", DesktopView.Users => "users",
        DesktopView.Startup => "startup", DesktopView.Hardware => "hardware", DesktopView.AppHistory => "apphistory",
        DesktopView.Connections => "connections", _ => "performance"
    };

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const string taskmgr = @"C:\Windows\System32\Taskmgr.exe";
        Require(Parse(["gui"]) == new LaunchRequest(false, null), "Plain launch changed.");
        Require(Parse(["gui", taskmgr]) == new LaunchRequest(false, null), "Image File Execution Options path was not ignored.");
        Require(Parse(["gui", taskmgr, "/0", "/startup", "/7"]) == new LaunchRequest(false, null), "Task Manager arguments were not ignored.");
        Require(Parse(["gui", "taskmgr.EXE", "--smoke=a", "--view=Services"]) == new LaunchRequest(false, null), "Arguments after the Task Manager path were honored.");
        Require(Parse(["gui", "--view=services"]) == new LaunchRequest(false, DesktopView.Services), "The Services view was not parsed.");
        Require(Parse(["gui", "--view=users"]) == new LaunchRequest(false, DesktopView.Users), "The Users view was not parsed.");
        Require(Parse(["gui", "--view=APPLICATIONS", "--view=Processes"]) == new LaunchRequest(false, DesktopView.Applications), "The first view did not win.");
        Require(Parse(["gui", "--view=Processes"]).View == DesktopView.Processes, "The Processes view was not parsed.");
        Require(Parse(["gui", "--view=Startup"]).View == DesktopView.Startup, "The Startup view was not parsed.");
        Require(Parse(["gui", "--view=hardware"]).View == DesktopView.Hardware && Parse(["gui", "--view=performance"]).View == DesktopView.Performance,
            "The Hardware or Performance view was not parsed.");
        Require(Parse(["gui", "--view=AppHistory"]).View == DesktopView.AppHistory, "The App history view was not parsed.");
        foreach (var each in Enum.GetValues<DesktopView>())
            Require(ViewFromName(ViewName(each)) == each, "A view does not survive its name round trip: " + each);
        Require(Parse(["gui", "--view=Bogus", "--view=", "--view=1", "/7", "--unknown", "--unknown=x", ""]) == new LaunchRequest(false, null), "Unknown arguments changed behavior.");
        foreach (string qa in new[] { "--smoke=a", "--bench-sort=a", "--bench-sort-no-icons", "--check-events=a", "--check-actions=a", "--check-dump=a",
            "--check-applications=a", "--check-details=a", "--profile-ticks=a", "--diagnose-gaps=a" })
            Require(Parse(["gui", qa]).Independent && Parse(["gui", "--view=Services", qa]).Independent, "A QA switch joined the single instance: " + qa);
        Require(Value(Filter(["gui", taskmgr, "--check-dump=x"], false), "--check-dump=") is null, "A switch after the Task Manager path was honored.");
        Require(Filter(["gui", taskmgr, "/4"], false) is ["gui"] && Filter(["gui", taskmgr, "/0", "/STARTUP", "/7"], true) is ["gui", "--view=startup"]
            && Parse(Filter(["gui", taskmgr, "/0", "/startup"], false)) == new LaunchRequest(false, DesktopView.Startup), "The Task Manager startup request was not mapped to the startup view.");
        Require(Filter(["gui", "--view=services", "taskmgr.exe", "--view=processes"], false) is ["gui", "--view=services"], "Arguments after a later taskmgr.exe were kept.");
        Require(Value(Filter(["gui", "--check-dump=x"], false), "--check-dump=") == "x", "A standard QA launch lost its switch.");
        Require(Filter(["gui", "--check-dump=x", "--smoke=y", "--bench-sort-no-icons", "--profile-ticks=z", "--diagnose-gaps=w", "--view=services"], true)
            is ["gui", "--view=services"], "An elevated process kept a QA or diagnostic switch.");
        Require(!Parse(Filter(["gui", "--check-dump=x"], true)).Independent, "An elevated QA launch stayed independent.");
        Require(!Parse(["gui", "--perf-log=a", "--perf-probe"]).Independent && Filter(["gui", "--perf-log=a", "--perf-probe", "--view=services"], true) is ["gui", "--view=services"]
            && Filter(["gui", "--perf-log=a"], false) is ["gui", "--perf-log=a"], "A measurement switch changed the launch or survived in an elevated process.");
        Require(Enum.GetValues<DesktopView>().All(view => ViewFromName(ViewName(view)) == view && Parse(["gui", "--view=" + ViewName(view)]).View == view),
            "A view name did not survive the round trip through --view or the saved start page.");
        Require(MainWindow.NavigationOrder.Order().SequenceEqual(Enum.GetValues<DesktopView>()), "The navigation order lost or repeated a view.");
        Require(MainWindow.CycleView(DesktopView.Applications, 1) == DesktopView.Processes && MainWindow.CycleView(DesktopView.Startup, 1) == DesktopView.AppHistory && MainWindow.CycleView(DesktopView.AppHistory, 1) == DesktopView.Connections
            && MainWindow.CycleView(DesktopView.Connections, 1) == DesktopView.Applications
            && MainWindow.CycleView(DesktopView.Applications, -1) == DesktopView.Connections && MainWindow.CycleView(DesktopView.Services, -1) == DesktopView.Performance,
            "Ctrl+Tab did not follow the sidebar order or did not wrap around.");
        Require(Parse(["gui", "--hidden"]) == new LaunchRequest(false, null, true) && Parse(["gui", "--HIDDEN"]).Hidden
            && Parse(["gui", "--hidden", "--view=services"]) == new LaunchRequest(false, DesktopView.Services, true)
            && Parse(["gui", "--view=users", "--hidden"]) == new LaunchRequest(false, DesktopView.Users, true), "The hidden start was not parsed alone or beside a view.");
        Require(!Parse(["gui"]).Hidden && !Parse(["gui", "hidden"]).Hidden && !Parse(["gui", "--hidden=1"]).Hidden && !Parse(["gui", "--hiddenx"]).Hidden
            && !Parse(["gui", "/hidden"]).Hidden, "A different argument started the application hidden.");
        Require(Parse(["gui", "--hidden", "--smoke=a"]) == new LaunchRequest(true, null) && Parse(["gui", "--check-dump=a", "--hidden"]) == new LaunchRequest(true, null),
            "A QA run started hidden.");
        Require(!Parse(["gui", taskmgr, "--hidden"]).Hidden && Filter(["gui", taskmgr, "--hidden"], false) is ["gui"]
            && Filter(["gui", "--view=services", "taskmgr.exe", "--hidden"], true) is ["gui", "--view=services"], "A hidden start asked for by the caller of Task Manager was honored.");
        Require(Filter(["gui", "--hidden", "--view=services"], true) is ["gui", "--hidden", "--view=services"] && Parse(Filter(["gui", "--hidden", "--smoke=a"], true)).Hidden,
            "An elevated process lost the hidden start, or a QA switch it drops still showed the window.");
        Require(ElevationPreference.RelaunchArguments(true, false, ["gui", "--hidden"]) is ["--hidden", _] relaunch && Parse(["gui", .. relaunch]) == new LaunchRequest(false, null, true),
            "The relaunch as administrator lost the hidden start.");
        Require(Parse(["gui", "--quit"]) == new LaunchRequest(false, null, false, true) && Parse(["gui", "--QUIT", "--hidden", "--view=services"]) == new LaunchRequest(false, DesktopView.Services, false, true)
            && !Parse(["gui"]).Quit && !Parse(["gui", "--quit=1"]).Quit && !Parse(["gui", "quit"]).Quit && !Parse(["gui", "/quit"]).Quit && !Parse(["gui", "--smoke=a", "--quit"]).Quit,
            "The request to close the running copy was not parsed, another argument asked for it, or a QA run carried it.");
        Require(!Parse(["gui", taskmgr, "--quit"]).Quit && Filter(["gui", taskmgr, "--quit"], true) is ["gui"] && Filter(["gui", "--quit"], true) is ["gui", "--quit"],
            "A caller of Task Manager could close the application, or an elevated uninstaller could not.");
        SingleInstance.Check();
    }
}

/// <summary>Allows one GUI instance per user, elevation level and logon session.</summary>
internal static partial class SingleInstance
{
    private static EventWaitHandle? signal;
    private static RegisteredWaitHandle? registration;
    private static MemoryMappedFile? viewRequest;
    private static nint adminNamespace;

    /// <summary>Returns true for the first instance; otherwise asks it to activate its window and returns false.</summary>
    internal static bool TryBecomePrimary()
    {
        try {
            bool elevated = LaunchArguments.IsElevated();
            string name = InstanceName(elevated);
            var handle = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool created);
            if (created) {
                signal = handle;
                // What a later launch asks for: the view in the first byte, a request to close in the second and the copy it is meant for in the
                // last eight. The section carries the token's default security, so a launch with lower rights cannot open it.
                try { viewRequest = MemoryMappedFile.CreateNew(name + ".View", RequestSize); }
                catch (IOException) { }
                return true;
            }
            using (handle) {
                // A background start finds the application running and leaves its window where it is.
                if (LaunchArguments.Parse(LaunchArguments.Current).Hidden) return false;
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                foreach (var other in System.Diagnostics.Process.GetProcessesByName(self.ProcessName)) {
                    using (other) if (other.Id != self.Id && other.SessionId == self.SessionId) AllowSetForegroundWindow(other.Id);
                }
                // The event carries no data, so the view this launch asked for goes into the section the first instance reads once.
                if (LaunchArguments.Parse(LaunchArguments.Current).View is { } view) {
                    try {
                        using var map = MemoryMappedFile.OpenExisting(name + ".View");
                        using var access = map.CreateViewAccessor(0, 1);
                        access.Write(0, (byte)((int)view + 1));
                    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                handle.Set();
            }
            return false;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or System.ComponentModel.Win32Exception) {
            return true;
        }
    }

    private static string InstanceName(bool admin)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        return $"{(admin ? AdminPrefix() : @"Local\")}NksTaskMgr.Gui.{identity.User?.Value}.{current.SessionId}.{(admin ? "admin" : "user")}";
    }

    /// <summary>
    /// The name prefix for the elevated copy. Its private namespace is bound to the Administrators group, which a standard-rights
    /// program can neither create nor open, so such a program cannot take the name first and stop the administrator's copy.
    /// </summary>
    private static string AdminPrefix()
    {
        nint boundary = CreateBoundaryDescriptor(NamespaceName, 0);
        if (boundary == 0) return @"Local\";
        try {
            Span<byte> administrators = stackalloc byte[68]; // SECURITY_MAX_SID_SIZE
            uint size = (uint)administrators.Length;
            if (!CreateWellKnownSid(WinBuiltinAdministratorsSid, 0, administrators, ref size) || !AddSIDToBoundaryDescriptor(ref boundary, administrators)) return @"Local\";
            adminNamespace = CreatePrivateNamespace(0, boundary, NamespaceName);
            if (adminNamespace == 0 && Marshal.GetLastPInvokeError() == ErrorAlreadyExists) adminNamespace = OpenPrivateNamespace(boundary, NamespaceName);
            return adminNamespace == 0 ? @"Local\" : NamespaceName + @"\";
        } finally { DeleteBoundaryDescriptor(boundary); }
    }

    /// <summary>The view a later launch asked for, consumed once.</summary>
    internal static DesktopView? TakeRequestedView()
    {
        if (viewRequest is null) return null;
        try {
            using var access = viewRequest.CreateViewAccessor(0, 1);
            int value = access.ReadByte(0) - 1; access.Write(0, (byte)0);
            return value >= 0 && Enum.IsDefined((DesktopView)value) ? (DesktopView)value : null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private const int RequestSize = 16, QuitOffset = 1, CopyOffset = 8, UndeliveredWaitMs = 3000;
    // Helpers that live exactly as long as the window that started them.
    private static readonly string[] OwnedHelpers = ["nks-collector-worker", "nks-icon-worker", "nks-details-worker", "nks-actions-worker", "nks-service-actions-worker",
        "nks-dump-worker", "nks-dump-worker-x86"];

    /// <summary>Tells the copies of the application apart by the path of their executable; letter case does not matter.</summary>
    internal static ulong CopyId(string path)
    {
        ulong hash = 14695981039346656037;
        foreach (char letter in Path.GetFullPath(path).ToUpperInvariant()) { hash ^= letter; hash *= 1099511628211; }
        return hash;
    }

    /// <summary>
    /// The request of a later launch to close, consumed once: true to close, false when it names a copy in another folder
    /// and the signal is not for this instance, null when there is none.
    /// </summary>
    internal static bool? TakeQuitRequest() => viewRequest is { } request && OwnPath() is { } own ? ReadQuit(request, CopyId(own)) : null;

    /// <summary>
    /// The path of this executable as Windows resolved it. Windows reports the path of another process the same way, so a
    /// copy started through a link or a substituted drive still compares equal.
    /// </summary>
    private static string? OwnPath() => ImagePath((uint)Environment.ProcessId) ?? Environment.ProcessPath;

    private static bool? ReadQuit(MemoryMappedFile request, ulong own)
    {
        try {
            using var access = request.CreateViewAccessor(0, RequestSize);
            if (access.ReadByte(QuitOffset) == 0) return null;
            ulong copy = access.ReadUInt64(CopyOffset);
            access.Write(QuitOffset, (byte)0); access.Write(CopyOffset, 0UL);
            return copy == own;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void WriteQuit(MemoryMappedFile request, ulong copy)
    {
        using var access = request.CreateViewAccessor(0, RequestSize);
        access.Write(CopyOffset, copy); access.Write(QuitOffset, (byte)1);
    }

    /// <summary>
    /// Asks the running instance of this executable to close and waits for it and the helpers it owns. Returns true when
    /// none of them is left, also when nothing was running. A copy in another folder is left alone. A copy the request
    /// cannot reach, one with higher rights than this process or one of another account, makes it return false after a
    /// short wait.
    /// </summary>
    internal static bool RequestQuit(int waitMs = 15000)
    {
        if (OwnPath() is not { } own) return false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var running = Copies(own, [Path.GetFileNameWithoutExtension(own)], out bool unknown);
        try {
            int wait = waitMs;
            if (running.Count > 0) {
                bool delivered = false;
                // An elevated uninstaller also reaches the copy the same user runs without elevation.
                foreach (bool admin in LaunchArguments.IsElevated() ? new[] { true, false } : new[] { false }) delivered |= Signal(InstanceName(admin), CopyId(own));
                // Without a delivered request only a copy that is already closing, and has released its name, will end.
                if (!delivered) wait = Math.Min(waitMs, UndeliveredWaitMs);
            }
            if (!Ended(running, wait)) return false;
        } finally { foreach (var process in running) process.Dispose(); }
        var helpers = Copies(own, OwnedHelpers, out _);
        try { return Ended(helpers, Math.Max(2000, waitMs - (int)clock.ElapsedMilliseconds)) && !unknown; }
        finally { foreach (var process in helpers) process.Dispose(); }
    }

    private static bool Signal(string name, ulong copy)
    {
        try {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle)) return false;
            using (handle) {
                using (var request = MemoryMappedFile.OpenExisting(name + ".View")) WriteQuit(request, copy);
                handle.Set();
                return true;
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { return false; }
    }

    /// <summary>
    /// Processes of this session, other than this one, that run the named executables from the folder of
    /// <paramref name="own"/>. <paramref name="unknown"/> is set when a process of such a name does not show its path, so
    /// it may be a copy from that folder.
    /// </summary>
    private static List<System.Diagnostics.Process> Copies(string own, string[] names, out bool unknown)
    {
        var found = new List<System.Diagnostics.Process>();
        unknown = false;
        string folder = Path.GetDirectoryName(Path.GetFullPath(own)) ?? "";
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        foreach (string name in names) {
            string expected = Path.Combine(folder, name + ".exe");
            foreach (var other in System.Diagnostics.Process.GetProcessesByName(name)) {
                bool match = false;
                try {
                    if (other.Id != self.Id && other.SessionId == self.SessionId) {
                        // The limited query also answers for a process with higher rights, which the module list does not.
                        string? path = ImagePath((uint)other.Id);
                        if (path is null) unknown = true;
                        else match = string.Equals(path, expected, StringComparison.OrdinalIgnoreCase);
                    }
                } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { unknown = true; }
                if (match) found.Add(other); else other.Dispose();
            }
        }
        return found;
    }

    private static unsafe string? ImagePath(uint pid)
    {
        nint process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == 0) return null;
        try {
            char[] buffer = new char[32768]; uint length = (uint)buffer.Length;
            fixed (char* text = buffer) return QueryFullProcessImageName(process, 0, text, ref length) ? new string(buffer, 0, (int)length) : null;
        } finally { CloseHandle(process); }
    }

    private static bool Ended(List<System.Diagnostics.Process> processes, int waitMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool all = true;
        foreach (var process in processes) {
            try { all &= process.WaitForExit(Math.Max(0, waitMs - (int)clock.ElapsedMilliseconds)); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { all = false; }
        }
        return all;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(CopyId(@"C:\Example\App\Tool.exe") == CopyId(@"c:\example\APP\tool.EXE") && CopyId(@"C:\Example\App\..\App\Tool.exe") == CopyId(@"C:\Example\App\Tool.exe")
            && CopyId(@"C:\Example\App\Tool.exe") != CopyId(@"C:\Example\Other\Tool.exe"), "Copies of the application were not told apart by their folder alone.");
        using var request = MemoryMappedFile.CreateNew(null, RequestSize);
        ulong own = CopyId(@"C:\Example\App\Tool.exe"), other = CopyId(@"C:\Example\Other\Tool.exe");
        using (var access = request.CreateViewAccessor(0, 1)) access.Write(0, (byte)3);
        Require(ReadQuit(request, own) is null, "An empty request closed the application.");
        WriteQuit(request, own);
        Require(ReadQuit(request, own) == true && ReadQuit(request, own) is null, "A request to close this copy was not read, or it was read twice.");
        WriteQuit(request, other);
        Require(ReadQuit(request, own) == false && ReadQuit(request, own) is null, "A request to close a copy in another folder closed this one, or it stayed pending.");
        using (var access = request.CreateViewAccessor(0, 1)) Require(access.ReadByte(0) == 3, "A request to close overwrote the requested view.");
    }

    /// <summary>Runs <paramref name="activate"/> on the UI thread whenever a later launch signals this instance.</summary>
    internal static void Listen(DispatcherQueue queue, Action activate)
    {
        if (signal is { } handle)
            registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => queue.TryEnqueue(() => activate()), null, Timeout.Infinite, false);
    }

    /// <summary>Releases the instance name so a launch during shutdown starts a new instance.</summary>
    internal static void Stop()
    {
        registration?.Unregister(null);
        registration = null;
        signal?.Dispose();
        signal = null;
        viewRequest?.Dispose();
        viewRequest = null;
        if (adminNamespace != 0) ClosePrivateNamespace(adminNamespace, 0);
        adminNamespace = 0;
    }

    private const string NamespaceName = "NksTaskMgr";
    private const uint QueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* path, ref uint length);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
    private const int WinBuiltinAdministratorsSid = 26, ErrorAlreadyExists = 183;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateBoundaryDescriptorW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateBoundaryDescriptor(string name, uint flags);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddSIDToBoundaryDescriptor(ref nint boundary, ReadOnlySpan<byte> sid);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteBoundaryDescriptor(nint boundary);

    [LibraryImport("kernel32.dll", EntryPoint = "CreatePrivateNamespaceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreatePrivateNamespace(nint attributes, nint boundary, string prefix);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenPrivateNamespaceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenPrivateNamespace(nint boundary, string prefix);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClosePrivateNamespace(nint handle, uint flags);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateWellKnownSid(int type, nint domain, Span<byte> sid, ref uint size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
